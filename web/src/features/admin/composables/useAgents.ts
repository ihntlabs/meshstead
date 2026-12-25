import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { until, useEventListener } from '@vueuse/core'
import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { onBeforeRouteLeave } from 'vue-router'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { useChat } from '@/features/chat/store'
import type { AgentSummary, ModelRoutingPolicy, ReasoningEffortChoice } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import {
  createAgent,
  deleteAgent,
  getSandbox,
  listAgents,
  listProviderModels,
  listProviders,
  listTools,
  updateAgent,
  type AgentInput,
  type ProviderModels,
  type SandboxView,
} from '../api'

let nextFallbackId = 0

export function newFallback(provider = '', model = '') {
  return { id: `fb-${++nextFallbackId}`, provider, model }
}

export function defaultModelRouting(): ModelRoutingPolicy {
  return {
    enabled: false,
    escalateOnHighEffort: true,
    escalateOnDoomLoop: true,
    escalateOnVerificationFailure: true,
    escalateOnContextOverflow: true,
    escalateOnComplexTask: true,
    useAdvisorBeforeEscalation: false,
  }
}

export function blankAgentDraft() {
  return {
    id: '',
    displayName: '',
    role: '',
    ttsVoice: '',
    provider: '',
    model: '',
    soul: '',
    tools: [] as string[],
    fallbacks: [] as { id: string; provider: string; model: string }[],
    escalationProvider: '',
    escalationModel: '',
    groupIds: [] as string[],
    knowledgeCollectionIds: [] as string[],
    contextWindow: '',
    commandSeconds: '',
    containers: false,
    skillReview: true,
    learns: true,
    memoryScope: 'Conversation' as 'Conversation' | 'Shared',
    excludePrivateChatsFromSharedMemory: false,
    defaultReasoningEffort: 'Auto' as ReasoningEffortChoice,
    modelRouting: defaultModelRouting(),
  }
}

export type AgentDraft = ReturnType<typeof blankAgentDraft>

function copyDraft(d: AgentDraft): AgentDraft {
  return {
    ...d,
    tools: d.tools.toSorted(),
    fallbacks: d.fallbacks.map((f) => newFallback(f.provider, f.model)),
    groupIds: d.groupIds.toSorted(),
    knowledgeCollectionIds: d.knowledgeCollectionIds.toSorted(),
    contextWindow: String(d.contextWindow ?? ''),
    commandSeconds: String(d.commandSeconds ?? ''),
    modelRouting: {
      ...d.modelRouting,
      useAdvisorBeforeEscalation: d.modelRouting.useAdvisorBeforeEscalation ?? false,
    },
  }
}

function stringArraysEqual(a: string[], b: string[]): boolean {
  if (a.length !== b.length) return false
  const sa = a.toSorted()
  const sb = b.toSorted()
  return sa.every((v, i) => v === sb[i])
}

function isDraftEqual(a: AgentDraft, b: AgentDraft): boolean {
  return (
    a.id === b.id
    && a.displayName === b.displayName
    && a.role === b.role
    && a.ttsVoice === b.ttsVoice
    && a.provider === b.provider
    && a.model === b.model
    && a.escalationProvider === b.escalationProvider
    && a.escalationModel === b.escalationModel
    && a.soul === b.soul
    && String(a.contextWindow ?? '') === String(b.contextWindow ?? '')
    && String(a.commandSeconds ?? '') === String(b.commandSeconds ?? '')
    && a.containers === b.containers
    && a.skillReview === b.skillReview
    && a.learns === b.learns
    && a.memoryScope === b.memoryScope
    && a.excludePrivateChatsFromSharedMemory === b.excludePrivateChatsFromSharedMemory
    && a.defaultReasoningEffort === b.defaultReasoningEffort
    && a.modelRouting.enabled === b.modelRouting.enabled
    && a.modelRouting.escalateOnHighEffort === b.modelRouting.escalateOnHighEffort
    && a.modelRouting.escalateOnDoomLoop === b.modelRouting.escalateOnDoomLoop
    && a.modelRouting.escalateOnVerificationFailure === b.modelRouting.escalateOnVerificationFailure
    && a.modelRouting.escalateOnContextOverflow === b.modelRouting.escalateOnContextOverflow
    && a.modelRouting.escalateOnComplexTask === b.modelRouting.escalateOnComplexTask
    && (a.modelRouting.useAdvisorBeforeEscalation ?? false) === (b.modelRouting.useAdvisorBeforeEscalation ?? false)
    && stringArraysEqual(a.tools, b.tools)
    && stringArraysEqual(a.groupIds, b.groupIds)
    && stringArraysEqual(a.knowledgeCollectionIds, b.knowledgeCollectionIds)
    && a.fallbacks.length === b.fallbacks.length
    && a.fallbacks.every((f, i) => f.provider === b.fallbacks[i]?.provider && f.model === b.fallbacks[i]?.model)
  )
}

const SANDBOX_UNREACHABLE = 'Sandbox is unreachable; containers cannot be enabled.'
const SANDBOX_TOO_OLD = 'Update the sandbox to enable containers.'
const IMAGE_WITHOUT_CONTAINERS = 'The sandbox runtime image does not support containers; rebuild it to enable them.'
export const ALWAYS_ON_CONTAINERS_HINT = 'Always enabled when commands have sudo (microVM sandbox).'

function containersRefusal(view: SandboxView | undefined, failed: boolean): string | null {
  if (failed || (view && (!view.configured || !view.reachable))) return SANDBOX_UNREACHABLE
  if (!view) return null
  if (!view.machine || !view.machine.containersSupported) return SANDBOX_TOO_OLD
  return view.machine.imageHasContainers ? null : IMAGE_WITHOUT_CONTAINERS
}

export function useAgents() {
  const queryClient = useQueryClient()
  const chat = useChat()
  const session = useSession()

  const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
  const providerNamesQuery = useQuery({ queryKey: keys.providers.names(), queryFn: listProviders })
  const toolsQuery = useQuery({ queryKey: keys.tools.all(), queryFn: listTools })
  const sandboxQuery = useQuery({ queryKey: keys.sandbox.status(), queryFn: getSandbox })

  const agents = computed(() => (agentsQuery.data.value ?? []).filter((a) => !a.isPersonalExternal))
  const providers = computed(() => providerNamesQuery.data.value ?? [])
  const installed = computed(() => toolsQuery.data.value ?? [])
  const tools = computed(() => installed.value.filter((t) => !t.automatic))

  const editing = shallowRef<string | null>(null)
  const editingAgent = computed(() => (editing.value ? (agentsQuery.data.value ?? []).find((a) => a.id === editing.value) ?? null : null))
  const isExternalAcp = computed(() => editingAgent.value?.runtime === 'ExternalAcp')
  const isExternalA2a = computed(() => editingAgent.value?.runtime === 'ExternalA2a')
  const isManagedExternal = computed(() => isExternalAcp.value || isExternalA2a.value)
  const form = ref<AgentDraft>(blankAgentDraft())
  const baseline = ref<AgentDraft>(blankAgentDraft())

  const uninstalled = computed(() =>
    toolsQuery.data.value ? form.value.tools.filter((name) => !installed.value.some((t) => t.name === name)) : [],
  )
  const loading = computed(() => agentsQuery.isPending.value || providerNamesQuery.isPending.value || toolsQuery.isPending.value)
  const dirty = computed(() => !isDraftEqual(form.value, baseline.value))
  const loadedContainers = computed(() => baseline.value.containers)
  const isNew = computed(() => editing.value === null)

  const providerModelsQuery = useQuery({
    queryKey: computed(() => ['providers', 'models', form.value.provider] as const),
    queryFn: () => listProviderModels(form.value.provider),
    enabled: computed(() => Boolean(form.value.provider)),
    retry: false,
  })

  const offered = computed<ProviderModels>(() => {
    if (!form.value.provider) return { models: null }
    if (providerModelsQuery.isError.value) {
      return { models: null, error: `Couldn't ask ${form.value.provider} for its models.` }
    }
    return providerModelsQuery.data.value ?? { models: null }
  })

  function chooseProvider(provider: string) {
    if (provider === form.value.provider) return
    form.value.provider = provider
    form.value.model = provider === baseline.value.provider ? baseline.value.model : ''
  }

  const notOffered = computed(() => {
    const models = offered.value.models
    return models && form.value.model && !models.includes(form.value.model) ? form.value.model : null
  })

  const maxBackups = 2
  const backupModelMissing = computed(() => form.value.fallbacks.some((f) => !f.model.trim()))
  const hasEscalation = computed(() => Boolean(form.value.escalationProvider && form.value.escalationModel.trim()))
  const escalationModelMissing = computed(() => {
    const hasProvider = Boolean(form.value.escalationProvider)
    const hasModel = Boolean(form.value.escalationModel.trim())
    return hasProvider !== hasModel
  })
  const modelRoutingInvalid = computed(() => {
    const mr = form.value.modelRouting
    if (!mr.enabled) return false
    if (!hasEscalation.value) return true
    const hasAnyTrigger = Boolean(
      mr.escalateOnHighEffort
      || mr.escalateOnDoomLoop
      || mr.escalateOnVerificationFailure
      || mr.escalateOnContextOverflow
      || mr.escalateOnComplexTask
      || mr.useAdvisorBeforeEscalation,
    )
    return !hasAnyTrigger
  })
  function addBackup() {
    if (form.value.fallbacks.length >= maxBackups) return
    form.value.fallbacks.push(newFallback(providers.value[0] ?? '', ''))
  }

  const commandSecondsInvalid = computed(() => {
    const v = form.value.commandSeconds
    return v !== '' && (!/^\d+$/.test(v) || Number(v) < 30 || Number(v) > 600)
  })

  function pristine() {
    const { tools: t, fallbacks, groupIds, knowledgeCollectionIds, containers, skillReview, learns, memoryScope, excludePrivateChatsFromSharedMemory, defaultReasoningEffort, modelRouting, ...text } = form.value
    return (
      t.length === 0
      && fallbacks.length === 0
      && groupIds.length === 0
      && knowledgeCollectionIds.length === 0
      && !containers
      && skillReview
      && learns
      && memoryScope === 'Conversation'
      && !excludePrivateChatsFromSharedMemory
      && defaultReasoningEffort === 'Auto'
      && !modelRouting.enabled
      && Object.values(text).every((v) => v === '')
    )
  }

  const confirmArchive = shallowRef(false)

  const saveAgent = useMutation({
    mutationFn: ({ id, input, create }: { id: string; input: AgentInput; create: boolean; draft: AgentDraft }) =>
      create ? createAgent(id.trim(), input) : updateAgent(id, input),
    onSuccess: (_result, { id, input, draft }) => {
      baseline.value = draft
      editing.value = id
      void queryClient.invalidateQueries({ queryKey: keys.agents.root() })
      void chat.loadDirectory()
      toast.success(`${input.displayName} saved.`)
    },
    onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The agent was not saved.'),
  })

  const archiveAgent = useMutation({
    mutationFn: (id: string) => deleteAgent(id),
    onSuccess: (_res, id) => {
      confirmArchive.value = false
      const remaining = agents.value.filter((a) => a.id !== id)
      if (remaining[0]) open(remaining[0])
      else openNew()
      void queryClient.invalidateQueries({ queryKey: keys.agents.root() })
      void chat.loadDirectory()
      toast.success('Agent archived.')
    },
    onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The agent could not be archived.'),
  })

  const busy = computed(() => saveAgent.isPending.value || archiveAgent.isPending.value)

  function show(id: string | null, draft: AgentDraft) {
    editing.value = id
    baseline.value = copyDraft(draft)
    form.value = copyDraft(draft)
    saveAgent.reset()
  }

  function openNew() {
    show(null, { ...blankAgentDraft(), provider: providerNamesQuery.data.value?.[0] ?? '' })
  }

  function open(agent: AgentSummary) {
    show(agent.id, {
      id: agent.id,
      displayName: agent.displayName,
      role: agent.role ?? '',
      ttsVoice: agent.ttsVoice ?? '',
      provider: agent.provider ?? '',
      model: agent.model ?? '',
      soul: agent.soul ?? '',
      tools: [...(agent.tools ?? [])],
      fallbacks: (agent.fallbacks ?? []).map((f) => newFallback(f.provider, f.model)),
      escalationProvider: agent.escalationModel?.provider ?? '',
      escalationModel: agent.escalationModel?.model ?? '',
      groupIds: [...(agent.groupIds ?? [])],
      knowledgeCollectionIds: [...(agent.knowledgeCollectionIds ?? [])],
      contextWindow: agent.contextWindow == null ? '' : String(agent.contextWindow),
      commandSeconds: agent.commandSeconds == null ? '' : String(agent.commandSeconds),
      containers: agent.containers === true,
      skillReview: agent.skillReview !== false,
      learns: agent.learns !== false,
      memoryScope: agent.memoryScope ?? 'Conversation',
      excludePrivateChatsFromSharedMemory: agent.excludePrivateChatsFromSharedMemory === true,
      defaultReasoningEffort: agent.defaultReasoningEffort ?? 'Auto',
      modelRouting: agent.modelRouting
        ? {
            ...defaultModelRouting(),
            ...agent.modelRouting,
            useAdvisorBeforeEscalation: agent.modelRouting.useAdvisorBeforeEscalation ?? false,
          }
        : defaultModelRouting(),
    })
  }

  const initialized = shallowRef(false)
  watch(
    [() => agentsQuery.data.value, () => providerNamesQuery.data.value],
    ([agentList, providerList]) => {
      if (initialized.value || !agentList || !providerList) return
      initialized.value = true
      if (!pristine()) {
        baseline.value.provider ||= providerList[0] ?? ''
        form.value.provider ||= providerList[0] ?? ''
        return
      }
      const orgAgents = agentList.filter((a) => !a.isPersonalExternal)
      if (orgAgents[0]) open(orgAgents[0])
      else openNew()
    },
    { immediate: true },
  )

  const asking = shallowRef<((leave: boolean) => void) | null>(null)
  function answer(leave: boolean) {
    asking.value?.(leave)
    asking.value = null
  }

  async function mayLeave(): Promise<boolean> {
    if (!session.me) return true
    if (busy.value) await until(busy).toBe(false)
    if (!dirty.value) return true
    answer(false)
    const { promise, resolve } = Promise.withResolvers<boolean>()
    asking.value = resolve
    return promise
  }

  async function edit(agent: AgentSummary) {
    if (agent.id !== editing.value && (await mayLeave())) open(agent)
  }

  async function startNew() {
    if (!isNew.value && (await mayLeave())) openNew()
  }

  function discard() {
    form.value = copyDraft(baseline.value)
    saveAgent.reset()
  }

  onBeforeRouteLeave(() => mayLeave())
  useEventListener(window, 'beforeunload', (e: BeforeUnloadEvent) => {
    if (dirty.value || busy.value) e.preventDefault()
  })
  onBeforeUnmount(() => {
    answer(true)
  })

  const refusal = computed(() => containersRefusal(sandboxQuery.data.value, sandboxQuery.isError.value))
  const alwaysOn = computed(() => {
    const view = sandboxQuery.data.value
    return view?.isolation === 'microvm' && view.machine?.guestCompose === true
  })
  const containersLocked = computed(
    () => !loadedContainers.value && !form.value.containers && (sandboxQuery.isPending.value || refusal.value !== null),
  )
  const showRefusal = computed(() => !loadedContainers.value && refusal.value !== null)

  function addSuggestedTools(names: string[]) {
    form.value.tools = [...new Set([...form.value.tools, ...names.filter((n) => tools.value.some((t) => t.name === n))])].sort()
  }

  const allToolsOn = computed(() => tools.value.length > 0 && tools.value.every((t) => form.value.tools.includes(t.name)))

  function suggestRole(summary: string) {
    if (form.value.role.trim() === '') form.value.role = summary
  }

  const saveError = computed(() => {
    const e = saveAgent.error.value
    return e ? (e instanceof ApiError ? e.message : 'The agent was not saved.') : null
  })

  const error = computed(() => {
    const failed = [agentsQuery, providerNamesQuery, toolsQuery].find((q) => q.error.value)
    return failed ? (failed.error.value instanceof ApiError ? failed.error.value.message : 'Could not load agents.') : null
  })

  function save() {
    if (isManagedExternal.value || commandSecondsInvalid.value || busy.value || !form.value.provider || !form.value.model.trim() || backupModelMissing.value || escalationModelMissing.value || modelRoutingInvalid.value) return
    const draft = copyDraft(form.value)
    const { id, ...rest } = draft
    const hadEscalation = Boolean(baseline.value.escalationProvider && baseline.value.escalationModel.trim())
    const nextEscalation = rest.escalationProvider && rest.escalationModel.trim()
      ? { provider: rest.escalationProvider, model: rest.escalationModel.trim() }
      : null
    const input: AgentInput = {
      displayName: rest.displayName,
      role: rest.role,
      ttsVoice: rest.ttsVoice.trim(),
      soul: rest.soul,
      provider: rest.provider,
      model: rest.model,
      tools: rest.tools,
      fallbacks: rest.fallbacks.map((f) => ({ provider: f.provider, model: f.model.trim() })),
      escalationModel: nextEscalation,
      ...(!isNew.value && hadEscalation && !nextEscalation ? { clearEscalationModel: true } : {}),
      groupIds: rest.groupIds,
      knowledgeCollectionIds: rest.knowledgeCollectionIds,
      contextWindow: rest.contextWindow === '' ? null : Number(rest.contextWindow),
      commandSeconds: rest.commandSeconds === '' ? null : Number(rest.commandSeconds),
      memoryScope: rest.memoryScope,
      excludePrivateChatsFromSharedMemory: rest.memoryScope === 'Shared' ? rest.excludePrivateChatsFromSharedMemory : false,
      defaultReasoningEffort: rest.defaultReasoningEffort === 'Auto' ? null : rest.defaultReasoningEffort,
      modelRouting: rest.modelRouting.enabled
        ? { ...rest.modelRouting, useAdvisorBeforeEscalation: Boolean(rest.modelRouting.useAdvisorBeforeEscalation) }
        : defaultModelRouting(),
    }
    if (!isNew.value && !alwaysOn.value && rest.containers !== baseline.value.containers) input.containers = rest.containers
    if (!isNew.value && rest.skillReview !== baseline.value.skillReview) input.skillReview = rest.skillReview
    if (!isNew.value && rest.learns !== baseline.value.learns) input.learns = rest.learns
    saveAgent.mutate({ id, input, create: isNew.value, draft: { ...draft, id: draft.id.trim() } })
  }

  return {
    agents,
    providers,
    tools,
    uninstalled,
    loading,
    editing,
    editingAgent,
    isExternalAcp,
    isExternalA2a,
    isManagedExternal,
    form,
    dirty,
    isNew,
    offered,
    chooseProvider,
    notOffered,
    maxBackups,
    backupModelMissing,
    escalationModelMissing,
    modelRoutingInvalid,
    addBackup,
    commandSecondsInvalid,
    confirmArchive,
    archiveAgent,
    busy,
    asking,
    answer,
    edit,
    startNew,
    discard,
    refusal,
    alwaysOn,
    containersLocked,
    showRefusal,
    addSuggestedTools,
    allToolsOn,
    suggestRole,
    saveError,
    error,
    save,
  }
}
