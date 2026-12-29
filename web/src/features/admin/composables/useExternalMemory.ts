import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import {
  deleteExternalMemoryProvider,
  getExternalMemoryBanks,
  getExternalMemoryProvider,
  listAgents,
  listPeople,
  listSharedRooms,
  saveExternalMemoryProvider,
  testExternalMemoryProvider,
  type ExternalMemoryBankMapping,
  type ExternalMemoryMode,
  type ExternalMemoryProviderKind,
  type ExternalMemoryTestView,
} from '../api'
import { listGroups } from '../groupsApi'
import { listMcpServers, type McpServerView } from '../integrationsApi'

export function useExternalMemory() {
  const queryClient = useQueryClient()

  const setting = useQuery({
    queryKey: keys.externalMemory.setting(),
    queryFn: getExternalMemoryProvider,
  })
  const view = computed(() => setting.data.value)

  const providerKind = shallowRef<ExternalMemoryProviderKind>('None')
  const baseUrl = shallowRef('')
  const bankPrefix = shallowRef('')
  const apiKey = shallowRef('')
  const mode = shallowRef<ExternalMemoryMode>('Augment')
  const timeoutSeconds = shallowRef('3')
  const isolatePrivateByAgent = shallowRef(false)
  const bankMappings = shallowRef<ExternalMemoryBankMapping[]>([])
  const mcpServerSlug = shallowRef('')
  const mcpRecallTool = shallowRef('')
  const mcpRecallQueryArg = shallowRef('query')
  const mcpRetainTool = shallowRef('__none__')
  const mcpRetainTextArg = shallowRef('content')
  const mcpScopeArg = shallowRef('')
  const mcpForgetTool = shallowRef('__none__')
  const mcpForgetIdArg = shallowRef('id')

  const isConfigured = computed(() => providerKind.value !== 'None')
  const isMcp = computed(() => providerKind.value === 'Mcp')

  const mcpServersQuery = useQuery({
    queryKey: keys.mcp.all(),
    queryFn: listMcpServers,
    enabled: isMcp,
  })
  const mcpServers = computed<McpServerView[]>(() => mcpServersQuery.data.value ?? [])
  const selectedMcpServer = computed(() =>
    mcpServers.value.find((s) => s.slug === mcpServerSlug.value) ?? null,
  )
  const mcpTools = computed(() => selectedMcpServer.value?.tools ?? [])

  const peopleQuery = useQuery({
    queryKey: keys.people.all(),
    queryFn: listPeople,
    enabled: isConfigured,
  })
  const roomsQuery = useQuery({
    queryKey: keys.rooms.all(),
    queryFn: listSharedRooms,
    enabled: isConfigured,
  })
  const agentsQuery = useQuery({
    queryKey: keys.agents.all(),
    queryFn: listAgents,
    enabled: isConfigured,
  })
  const banksQuery = useQuery({
    queryKey: keys.externalMemory.banks(),
    queryFn: getExternalMemoryBanks,
    enabled: isConfigured,
  })
  const groupsQuery = useQuery({
    queryKey: keys.groups.all(),
    queryFn: listGroups,
    enabled: isConfigured,
  })

  const people = computed(() => peopleQuery.data.value ?? [])
  const rooms = computed(() => roomsQuery.data.value ?? [])
  const groups = computed(() => groupsQuery.data.value ?? [])
  const agents = computed(() => agentsQuery.data.value ?? [])
  const computedBanks = computed(() => banksQuery.data.value?.computedBanks ?? [])

  const refusal = shallowRef<string | null>(null)
  const testResult = shallowRef<ExternalMemoryTestView | null>(null)

  function clearFeedback() {
    refusal.value = null
    testResult.value = null
  }

  function follow() {
    const v = view.value
    if (!v) return
    providerKind.value = v.providerKind
    baseUrl.value = v.baseUrl ?? ''
    bankPrefix.value = v.bankPrefix ?? ''
    apiKey.value = ''
    mode.value = v.mode
    timeoutSeconds.value = String(v.timeoutSeconds ?? 3)
    isolatePrivateByAgent.value = v.isolatePrivateByAgent ?? false
    bankMappings.value = (v.bankMappings ?? []).map((m) => ({ ...m }))
    mcpServerSlug.value = v.mcpServerSlug ?? ''
    mcpRecallTool.value = v.mcpRecallTool ?? ''
    mcpRecallQueryArg.value = v.mcpRecallQueryArg ?? 'query'
    mcpRetainTool.value = v.mcpRetainTool || '__none__'
    mcpRetainTextArg.value = v.mcpRetainTextArg ?? 'content'
    mcpScopeArg.value = v.mcpScopeArg ?? ''
    mcpForgetTool.value = v.mcpForgetTool || '__none__'
    mcpForgetIdArg.value = v.mcpForgetIdArg ?? 'id'
  }

  let followed = false
  watch(
    view,
    (v) => {
      if (!v || followed) return
      followed = true
      follow()
    },
    { immediate: true },
  )

  function onSelectMcpServer(slug: string) {
    mcpServerSlug.value = slug
    clearFeedback()
    const server = mcpServers.value.find((s) => s.slug === slug)
    if (!server) return
    const firstRead = server.tools.find((t) => t.effect === 'Read' || /recall|search|query|get|list/i.test(t.remoteName))
    if (firstRead) onSelectRecallTool(firstRead.remoteName)
    else mcpRecallTool.value = server.tools[0]?.remoteName ?? ''
    const firstWrite = server.tools.find((t) => t.effect === 'Write' && /retain|save|add|store|remember|create/i.test(t.remoteName))
    if (firstWrite) onSelectRetainTool(firstWrite.remoteName)
    else mcpRetainTool.value = '__none__'
    const firstForget = server.tools.find((t) => t.effect === 'Write' && /forget|delete|remove|erase/i.test(t.remoteName))
    if (firstForget) onSelectForgetTool(firstForget.remoteName)
    else mcpForgetTool.value = '__none__'
  }

  function onSelectRecallTool(toolName: string) {
    mcpRecallTool.value = toolName
    clearFeedback()
    if (!mcpRecallQueryArg.value) mcpRecallQueryArg.value = 'query'
  }

  function onSelectRetainTool(toolName: string) {
    mcpRetainTool.value = toolName
    clearFeedback()
    if (toolName === '__none__') return
    if (!mcpRetainTextArg.value) mcpRetainTextArg.value = 'content'
  }

  function onSelectForgetTool(toolName: string) {
    mcpForgetTool.value = toolName
    clearFeedback()
    if (toolName === '__none__') return
    if (!mcpForgetIdArg.value) mcpForgetIdArg.value = 'id'
  }

  const keyPlaceholder = computed(() =>
    view.value?.apiKeySet ? (view.value.apiKeyLast4 ? `•••• ${view.value.apiKeyLast4}` : '••••') : '',
  )

  function addMapping(mapping: Omit<ExternalMemoryBankMapping, 'id'>) {
    clearFeedback()
    bankMappings.value = [
      ...bankMappings.value,
      {
        id: `draft-${Date.now()}-${Math.random().toString(36).slice(2, 7)}`,
        ...mapping,
      },
    ]
  }

  function removeMapping(id: string) {
    clearFeedback()
    bankMappings.value = bankMappings.value.filter((m) => m.id !== id)
  }

  const save = useMutation({
    mutationFn: (kind: ExternalMemoryProviderKind) =>
      saveExternalMemoryProvider({
        providerKind: kind,
        baseUrl: kind === 'Hindsight' ? baseUrl.value.trim() || null : null,
        bankPrefix: kind === 'None' ? null : bankPrefix.value.trim() || null,
        apiKey: kind === 'Hindsight' ? apiKey.value.trim() || null : null,
        mode: mode.value,
        timeoutSeconds: Number.parseInt(timeoutSeconds.value, 10) || 3,
        isolatePrivateByAgent: kind === 'None' ? false : isolatePrivateByAgent.value,
        bankMappings:
          kind === 'None'
            ? []
            : bankMappings.value.map((m) => ({
                ...m,
                id: m.id.startsWith('draft-') ? '' : m.id,
              })),
        mcpServerSlug: kind === 'Mcp' ? mcpServerSlug.value.trim() || null : null,
        mcpRecallTool: kind === 'Mcp' ? mcpRecallTool.value.trim() || null : null,
        mcpRecallQueryArg: kind === 'Mcp' ? mcpRecallQueryArg.value.trim() || null : null,
        mcpRetainTool: kind === 'Mcp' && mcpRetainTool.value !== '__none__' ? mcpRetainTool.value.trim() || null : null,
        mcpRetainTextArg: kind === 'Mcp' ? mcpRetainTextArg.value.trim() || null : null,
        mcpScopeArg: kind === 'Mcp' ? mcpScopeArg.value.trim() || null : null,
        mcpForgetTool: kind === 'Mcp' && mcpForgetTool.value !== '__none__' ? mcpForgetTool.value.trim() || null : null,
        mcpForgetIdArg: kind === 'Mcp' && mcpForgetTool.value !== '__none__' ? mcpForgetIdArg.value.trim() || null : null,
      }),
    onMutate: clearFeedback,
    onSuccess: async (_result, kind) => {
      toast.success(kind === 'None' ? 'External memory turned off.' : 'External memory provider saved.')
      await queryClient.refetchQueries({ queryKey: keys.externalMemory.root() })
      follow()
    },
    onError: (e) => {
      if (e instanceof ApiError && e.status === 400) refusal.value = e.message
      else toast.error(e.message)
    },
  })

  const remove = useMutation({
    mutationFn: () => deleteExternalMemoryProvider(),
    onMutate: clearFeedback,
    onSuccess: async () => {
      toast.success('External memory provider removed.')
      await queryClient.refetchQueries({ queryKey: keys.externalMemory.root() })
      follow()
    },
    onError: (e) => {
      toast.error(e.message)
    },
  })

  const testConn = useMutation({
    mutationFn: () =>
      testExternalMemoryProvider({
        providerKind: providerKind.value,
        baseUrl: providerKind.value === 'Hindsight' ? baseUrl.value.trim() || null : null,
        bankPrefix: bankPrefix.value.trim() || null,
        apiKey: providerKind.value === 'Hindsight' ? apiKey.value.trim() || null : null,
        timeoutSeconds: Number.parseInt(timeoutSeconds.value, 10) || 3,
        mcpServerSlug: providerKind.value === 'Mcp' ? mcpServerSlug.value.trim() || null : null,
        mcpRecallTool: providerKind.value === 'Mcp' ? mcpRecallTool.value.trim() || null : null,
        mcpRetainTool:
          providerKind.value === 'Mcp' && mcpRetainTool.value !== '__none__' ? mcpRetainTool.value.trim() || null : null,
        mcpForgetTool:
          providerKind.value === 'Mcp' && mcpForgetTool.value !== '__none__' ? mcpForgetTool.value.trim() || null : null,
      }),
    onMutate: () => {
      clearFeedback()
    },
    onSuccess: (res) => {
      testResult.value = res
    },
    onError: (e) => {
      if (e instanceof ApiError && e.status === 400) refusal.value = e.message
      else toast.error(e.message)
    },
  })

  const busy = computed(() => save.isPending.value || remove.isPending.value)
  const testing = computed(() => testConn.isPending.value)
  const loadError = computed(() =>
    setting.error.value
      ? setting.error.value instanceof ApiError
        ? setting.error.value.message
        : 'External memory settings could not be loaded.'
      : null,
  )

  function submit() {
    if (busy.value) return
    save.mutate(providerKind.value)
  }

  return {
    setting,
    view,
    providerKind,
    baseUrl,
    bankPrefix,
    apiKey,
    mode,
    timeoutSeconds,
    isolatePrivateByAgent,
    bankMappings,
    mcpServerSlug,
    mcpRecallTool,
    mcpRecallQueryArg,
    mcpRetainTool,
    mcpRetainTextArg,
    mcpScopeArg,
    mcpForgetTool,
    mcpForgetIdArg,
    mcpServers,
    selectedMcpServer,
    mcpTools,
    people,
    rooms,
    groups,
    agents,
    computedBanks,
    banksPending: computed(() => banksQuery.isPending.value),
    keyPlaceholder,
    refusal,
    testResult,
    busy,
    testing,
    loadError,
    clearFeedback,
    onSelectMcpServer,
    onSelectRecallTool,
    onSelectRetainTool,
    onSelectForgetTool,
    addMapping,
    removeMapping,
    submit,
    runTest: () => testConn.mutate(),
    runRemove: () => remove.mutate(),
  }
}
