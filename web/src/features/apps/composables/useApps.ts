import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { listGroups } from '@/features/admin/groupsApi'
import { useSession } from '@/features/auth/store'
import { setPendingDraft } from '@/features/chat/lib/pendingDraft'
import { useChat } from '@/features/chat/store'
import { keys } from '@/shared/query/keys'
import {
  deleteApp,
  getApp,
  getAppBundle,
  getAppLimits,
  listApps,
  rollbackAppVersion,
  updateApp,
} from '../api'
import { buildAppBuilderPrompt, buildAppEditPrompt, DEFAULT_APP_STORAGE_LIMITS } from '../lib/builderPrompt'
import type { AppDetailView, AppFilter, AppScopeKind, UpdateAppInput } from '../types'

export interface LaunchBuilderInput {
  idea: string
  agentId: string
  scopeKind: AppScopeKind
  groupIds: string[]
}

export function useApps() {
  const route = useRoute()
  const router = useRouter()
  const chat = useChat()
  const session = useSession()
  const queryClient = useQueryClient()

  const selectedAppId = ref<string | null>(
    typeof route.params.appId === 'string' && route.params.appId ? route.params.appId : null,
  )
  const activeFilter = ref<AppFilter>('all')
  const launchBusy = ref(false)
  const launchError = ref<string | null>(null)

  watch(
    () => route.params.appId,
    (id) => {
      selectedAppId.value = typeof id === 'string' && id ? id : null
    },
  )

  onMounted(() => {
    if (!chat.agents.length) {
      void chat.loadDirectory().catch(() => undefined)
    }
  })

  const appsQuery = useQuery({
    queryKey: keys.apps.all(),
    queryFn: listApps,
  })

  const limitsQuery = useQuery({
    queryKey: keys.apps.limits(),
    queryFn: getAppLimits,
    staleTime: Number.POSITIVE_INFINITY,
  })

  const groupsQuery = useQuery({
    queryKey: keys.groups.all(),
    queryFn: listGroups,
  })

  const detailQuery = useQuery({
    queryKey: computed(() => keys.apps.one(selectedAppId.value ?? '')),
    queryFn: () => getApp(selectedAppId.value!),
    enabled: computed(() => Boolean(selectedAppId.value)),
  })

  const bundleQuery = useQuery({
    queryKey: computed(() =>
      keys.apps.bundle(selectedAppId.value ?? '', detailQuery.data.value?.currentVersion ?? 0),
    ),
    queryFn: () => getAppBundle(selectedAppId.value!),
    enabled: computed(() => Boolean(selectedAppId.value && detailQuery.data.value)),
  })

  const allApps = computed(() => appsQuery.data.value ?? [])
  const storageLimits = computed(() => limitsQuery.data.value ?? DEFAULT_APP_STORAGE_LIMITS)
  const groups = computed(() => groupsQuery.data.value ?? [])

  const availableAgents = computed(() =>
    chat.agents.filter((a) => (a.runtime ?? 'Native') === 'Native'),
  )

  const filterCounts = computed(() => {
    const me = session.me?.personId ?? null
    const list = allApps.value
    return {
      all: list.length,
      mine: list.filter((a) => me !== null && a.ownerPersonId === me).length,
      groups: list.filter((a) => a.scopeKind === 'Group').length,
      everyone: list.filter((a) => a.scopeKind === 'Org').length,
    }
  })

  const filteredApps = computed(() => {
    const me = session.me?.personId ?? null
    const list = allApps.value
    switch (activeFilter.value) {
      case 'mine':
        return list.filter((a) => me !== null && a.ownerPersonId === me)
      case 'groups':
        return list.filter((a) => a.scopeKind === 'Group')
      case 'everyone':
        return list.filter((a) => a.scopeKind === 'Org')
      default:
        return list
    }
  })

  function selectApp(appId: string) {
    selectedAppId.value = appId
    void router.push({ path: `/apps/${encodeURIComponent(appId)}` })
  }

  function backToGallery() {
    selectedAppId.value = null
    void router.push({ path: '/apps' })
  }

  function clearFilter() {
    activeFilter.value = 'all'
  }

  function syncDetail(detail: AppDetailView) {
    queryClient.setQueryData(keys.apps.one(detail.id), detail)
    void queryClient.invalidateQueries({ queryKey: keys.apps.all() })
  }

  const updateMutation = useMutation({
    mutationFn: ({ appId, input }: { appId: string; input: UpdateAppInput }) => updateApp(appId, input),
    onSuccess: (detail) => {
      toast.success(`Saved settings for "${detail.name}".`)
      syncDetail(detail)
    },
  })

  const rollbackMutation = useMutation({
    mutationFn: ({ appId, version }: { appId: string; version: number }) => rollbackAppVersion(appId, version),
    onSuccess: (detail) => {
      toast.success(`Restored "${detail.name}" to v${detail.currentVersion}.`)
      syncDetail(detail)
    },
  })

  const deleteMutation = useMutation({
    mutationFn: (appId: string) => deleteApp(appId),
    onSuccess: async (_res, appId) => {
      toast.success('Deleted app.')
      queryClient.removeQueries({ queryKey: keys.apps.one(appId) })
      await queryClient.invalidateQueries({ queryKey: keys.apps.root() })
      if (selectedAppId.value === appId) backToGallery()
    },
  })

  async function launchBuilderChat(input: LaunchBuilderInput) {
    if (launchBusy.value) return false
    launchBusy.value = true
    launchError.value = null
    try {
      const groupNameMap = new Map(groups.value.map((g) => [g.id, g.name]))
      const groupNames = input.groupIds.map((id) => groupNameMap.get(id) ?? id)
      const prompt = buildAppBuilderPrompt({
        idea: input.idea,
        scopeKind: input.scopeKind,
        groupIds: input.groupIds,
        groupNames,
      })
      const roomId = await chat.openPrivateRoom(input.agentId)
      setPendingDraft(roomId, prompt)
      await router.push(`/rooms/${encodeURIComponent(roomId)}/new`)
      return true
    } catch (err) {
      launchError.value = err instanceof Error ? err.message : 'Could not open a chat with that agent.'
      return false
    } finally {
      launchBusy.value = false
    }
  }

  async function openEditInChat(
    app: AppDetailView,
    options?: string | { changeNote?: string; agentId?: string },
  ) {
    const requestedAgentId = typeof options === 'object' ? options?.agentId : undefined
    const preferredAgent =
      (requestedAgentId && availableAgents.value.some((a) => a.id === requestedAgentId)
        ? requestedAgentId
        : app.sourceAgentId && availableAgents.value.some((a) => a.id === app.sourceAgentId)
          ? app.sourceAgentId
          : availableAgents.value[0]?.id) ?? null
    if (!preferredAgent) {
      toast.error('No agent is available to open this app in chat.')
      return false
    }
    try {
      const text = typeof options === 'string'
        ? options.trim() || buildAppEditPrompt(app)
        : buildAppEditPrompt(app, options?.changeNote)
      const roomId = await chat.openPrivateRoom(preferredAgent)
      setPendingDraft(roomId, text)
      await router.push(`/rooms/${encodeURIComponent(roomId)}/new`)
      return true
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Could not open chat.')
      return false
    }
  }

  return {
    appsQuery,
    limitsQuery,
    groupsQuery,
    detailQuery,
    bundleQuery,
    allApps,
    storageLimits,
    filteredApps,
    filterCounts,
    groups,
    availableAgents,
    selectedAppId,
    activeFilter,
    launchBusy,
    launchError,
    selectApp,
    backToGallery,
    clearFilter,
    updateMutation,
    rollbackMutation,
    deleteMutation,
    launchBuilderChat,
    openEditInChat,
  }
}
