import { api } from '@/shared/api/client'
import type { JobOutcome } from '@/features/settings/jobWords'
import type { AgentSummary, ModelRoutingPolicy, PersonSummary, ReasoningEffort, Room } from '@/features/chat/types'

export type Role = PersonSummary['role']
export type AgentInput = { displayName: string; role: string; soul: string; provider: string; model: string; tools: string[]; fallbacks?: { provider: string; model: string }[]; escalationModel?: { provider: string; model: string } | null; clearEscalationModel?: boolean; contextWindow: number | null; commandSeconds: number | null; containers?: boolean; skillReview?: boolean; learns?: boolean; ttsVoice?: string | null; groupIds?: string[]; knowledgeCollectionIds?: string[]; memoryScope?: 'Conversation' | 'Shared'; excludePrivateChatsFromSharedMemory?: boolean; defaultReasoningEffort?: ReasoningEffort | null; modelRouting?: ModelRoutingPolicy | null }
export type ToolInfo = { name: string; description: string; effect: 'Read' | 'Write' | 'Destructive'; note: string | null; group?: string; automatic?: boolean }

export const listPeople = () => api<PersonSummary[]>('/api/people')
export const addPerson = (displayName: string, role: Role, email?: string | null) =>
  api<{ personId: string; inviteCode: string; emailSent?: boolean }>('/api/people', {
    method: 'POST',
    body: { displayName, role, email: email ?? null },
  })
/** How one person signs in, as an admin sees it: their chosen sign-in name (null while they have none) and which ways they have. */
export type PersonSignIn = { personId: string; name: string | null; passkey: boolean; password: boolean; email: string | null; totp?: boolean }
export const listSignIns = () => api<PersonSignIn[]>('/api/admin/people/sign-in')
export const resetPersonTotp = (personId: string) =>
  api(`/api/admin/people/${encodeURIComponent(personId)}/reset-totp`, { method: 'POST' })
export const reissueInvite = (personId: string, sendEmail = false) =>
  api<{ personId: string; inviteCode: string; emailSent?: boolean }>(`/api/people/${personId}/invite`, {
    method: 'POST',
    body: { sendEmail },
  })
export const updatePersonEmail = (personId: string, email: string | null) =>
  api(`/api/admin/people/${encodeURIComponent(personId)}/email`, { method: 'PUT', body: { email } })
export const updatePersonRole = (personId: string, role: Role) =>
  api(`/api/admin/people/${encodeURIComponent(personId)}/role`, { method: 'PUT', body: { role } })
export const deactivatePerson = (personId: string) =>
  api(`/api/admin/people/${encodeURIComponent(personId)}/deactivate`, { method: 'POST' })
export const reactivatePerson = (personId: string) =>
  api(`/api/admin/people/${encodeURIComponent(personId)}/reactivate`, { method: 'POST' })
export type PersonErasureAccepted = { personId: string; requestedAt: string; completedAt: string | null }
export const erasePerson = (personId: string) =>
  api<PersonErasureAccepted>(`/api/admin/people/${encodeURIComponent(personId)}/erase`, { method: 'POST' })

export const listAgents = () => api<AgentSummary[]>('/api/agents')
export const listProviders = () => api<string[]>('/api/admin/providers')
export const listTools = () => api<ToolInfo[]>('/api/admin/tools')
/** `models` is null when the provider takes any name (echo) or couldn't be asked (`error` says why). */
export type ProviderModels = { models: string[] | null; error?: string | null }
export const listProviderModels = (provider: string) => api<ProviderModels>(`/api/admin/providers/${encodeURIComponent(provider)}/models`)

export type ProviderSetting = { name: string; kind: string; baseUrl: string | null; source: 'config' | 'stored'; keySet: boolean; keyLast4: string | null; keyUnreadable: boolean; account?: { email: string | null; plan: string | null; needsSignIn: boolean } | null }
export const listProviderSettings = () => api<ProviderSetting[]>('/api/admin/provider-settings')
export const saveProvider = (name: string, input: { kind: string; baseUrl: string | null; apiKey: string | null; create?: boolean }) =>
  api(`/api/admin/providers/${encodeURIComponent(name)}`, { method: 'PUT', body: input })
export const deleteProvider = (name: string) => api(`/api/admin/providers/${encodeURIComponent(name)}`, { method: 'DELETE' })
/** A ChatGPT sign-in in progress: the code the admin types at `verificationUrl`. The server holds it and asks OpenAI; the page only asks the server. */
export type ChatGptSignIn = { signInId: string; userCode: string; verificationUrl: string; expiresAt: string }
export type ChatGptSignInState = { state: 'waiting' | 'done' | 'expired' | 'refused'; title?: string | null }
const signInPath = (name: string) => `/api/admin/providers/${encodeURIComponent(name)}/chatgpt-sign-in`
export const startChatGptSignIn = (name: string, create = false) => api<ChatGptSignIn>(signInPath(name) + (create ? '?create=true' : ''), { method: 'POST' })
export const pollChatGptSignIn = (name: string, id: string) =>
  api<ChatGptSignInState>(`${signInPath(name)}/${encodeURIComponent(id)}/check`, { method: 'POST' })
export const cancelChatGptSignIn = (name: string, id: string) => api(`${signInPath(name)}/${encodeURIComponent(id)}`, { method: 'DELETE' })
export const createAgent = (id: string, input: AgentInput) => api('/api/agents', { method: 'POST', body: { id, ...input } })
export const updateAgent = (id: string, input: AgentInput) => api(`/api/agents/${encodeURIComponent(id)}`, { method: 'PUT', body: input })
export const deleteAgent = (id: string) => api(`/api/agents/${encodeURIComponent(id)}`, { method: 'DELETE' })

export type UsageRow = { day: string; agent: string; provider: string; model: string; calls: number; inputTokens: number; outputTokens: number; cachedInputTokens: number }
export const listUsage = (days = 30) => api<UsageRow[]>(`/api/admin/usage?days=${days}`)

/**
 * One job as the admin's table shows it: its operating facts, never what it is (no name, instruction or check). `id` is the job's own
 * id, `agent` the agent's id, `schedule` the schedule in words and `last` how its last run ended, with no reason.
 */
export type AdminJob = {
  id: string
  owner: string
  ownerName: string
  agent: string
  state: 'on' | 'paused' | 'done'
  running: boolean
  schedule: string
  /** The zone the schedule is in (an IANA id): the table shows the job's times in it. */
  timeZone: string
  nextRunAt: string | null
  last: { outcome: JobOutcome; ranAt: string; lateSeconds: number } | null
  tokensToday: number
  canPause: boolean
}
/** Every job in the org, most tokens today first. */
export const listAdminJobs = () => api<AdminJob[]>('/api/admin/jobs')
/** Pauses one job of anyone's in the org (204). Its owner is told, and can turn it back on. 404 when it is gone; 409 when it is not on. */
export const pauseAdminJob = (jobId: string) => api(`/api/admin/jobs/${encodeURIComponent(jobId)}/pause`, { method: 'POST' })

/** A starter soul template: its picker lines and the soul text it fills into the persona field. */
export type SoulTemplate = { id: string; title: string; summary: string; suggestedTools: string[]; soul: string }
export const listSoulTemplates = () => api<SoulTemplate[]>('/api/admin/soul-templates')

/** One part of the prompt every agent gets before the persona. */
export type PromptBlock = { key: string; title: string; text: string }
/** Estimated token footprint for one platform prompt block. */
export type PromptBlockBudget = { key: string; title: string; chars: number; estimatedTokens: number }
/** Deterministic baseline harness token budget summary for an agent's first turn. */
export type HarnessTokenBudget = {
  systemPromptChars: number
  systemPromptTokens: number
  skillsIndexChars: number
  skillsIndexTokens: number
  eagerToolCount: number
  foldedToolCount: number
  eagerToolSchemaChars: number
  eagerToolSchemaTokens: number
  totalBaselineTokens: number
  blocks: PromptBlockBudget[]
}
/** What every agent is told about the system it runs in, assembled for one agent. */
export type PlatformPromptView = {
  nameLine: string
  blocks: PromptBlock[]
  tailExample: string
  listeningExample: string
  budget?: HarnessTokenBudget | null
}
export const getPlatformPrompt = (id: string) => api<PlatformPromptView>(`/api/agents/${encodeURIComponent(id)}/platform-prompt`)

export type WorkspaceNetworkMode = 'full' | 'allowlist' | 'off'
export type NetworkPresetView = { id: string; name: string; description: string; patterns: string[] }
/** `since` and `byName` come from the latest change, and are null while the switch has never been touched. `byName` is a display name. */
export type WorkspaceNetworkView = {
  on: boolean
  since: string | null
  byName: string | null
  mode?: WorkspaceNetworkMode
  presets?: string[]
  allowedHosts?: string[]
  availablePresets?: NetworkPresetView[]
}
/** What the sandbox says about its machines; null when it isn't set up, can't be reached, or is from before it sent them. `totalMemoryMb` 0 means no sum check. */
/** `guestCompose`: a microVM guest that runs compose stacks on its own network (every workspace with sudo then runs containers). */
export type MachineView = { memoryMb: number; totalMemoryMb: number; imageHasContainers: boolean; containersSupported: boolean; guestCompose: boolean }
/** The machines running now and the memory the sandbox has reserved for them together. */
export type RunningMachinesView = { count: number; reservedMemoryMb: number }
/**
 * `isolation`, `isolationReason` and `machines` are null when the sandbox isn't set up, can't be reached, or is from before it said them.
 * `isolation` is `containers` or `microvm`; `isolationReason` is the one sentence behind it.
 */
export type OriginStatusView = {
  publicUrl: string
  isHttps: boolean
  previewEnabled: boolean
  previewWildcard: boolean
  previewOrigin: string | null
}

export type SandboxView = {
  configured: boolean
  reachable: boolean
  imagePresent: boolean
  warnings: string[]
  problem: string | null
  network: WorkspaceNetworkView
  machine: MachineView | null
  isolation: 'containers' | 'microvm' | null
  isolationReason: string | null
  machines: RunningMachinesView | null
  /** The nightly workspace backups (microVMs only); absent from an older sandbox. */
  backups?: BackupSummaryView | null
  origin?: OriginStatusView | null
}
/** `finishedAt` carries the sandbox's own offset: the page shows that wall time, not the browser's. `night` is null before any. */
export type BackupSummaryView = { night: string | null; finishedAt: string | null; copied: number; unchanged: number; skipped: number; failed: number; hour: number }
export const getSandbox = () => api<SandboxView>('/api/admin/sandbox')
/** Turns workspace network on or off for the org (204). A body without `on` or `mode` is a 400 with one plain sentence; 409 when the org was saved by something else at the same moment. */
export const setWorkspaceNetwork = (on: boolean) => api('/api/admin/workspace-network', { method: 'PUT', body: { on } })
export type WorkspaceNetworkPolicyUpdate = { mode: WorkspaceNetworkMode; presets?: string[]; allowedHosts?: string[] }
export const setWorkspaceNetworkPolicy = (policy: WorkspaceNetworkPolicyUpdate) =>
  api('/api/admin/workspace-network', { method: 'PUT', body: policy })

export type WorkspaceEgressGrant = {
  id: string
  workspaceKey: string
  hostPattern: string
  scope: 'temporary' | 'workspace'
  grantedByName: string
  grantedAt: string
  expiresAt: string | null
}
export const listWorkspaceEgressGrants = () => api<WorkspaceEgressGrant[]>('/api/admin/workspace-network/grants')
export const revokeWorkspaceEgressGrant = (grantId: string) =>
  api(`/api/admin/workspace-network/grants/${encodeURIComponent(grantId)}`, { method: 'DELETE' })

/** `label` is null for a rule on something the admin can't see; `where` then says so in words. */
export type AdminStandingApproval = { id: string; ownerName: string; tool: string; label: string | null; where: string; createdAt: string }
export const listAllStandingApprovals = () => api<AdminStandingApproval[]>('/api/admin/standing-approvals')
export const takeBackStandingApproval = (id: string) => api(`/api/admin/standing-approvals/${encodeURIComponent(id)}`, { method: 'DELETE' })

/** One address on the local network or non-HTTPS port that Meshstead may reach: `addresses` are pinned IPs for LAN hosts (empty for public hosts), `allowedByName` a display name. */
export type NetworkEntry = {
  id: string
  host: string
  port: number
  addresses: string[]
  allowedByName: string
  allowedAt: string
  alias?: string | null
  sshUser?: string | null
  sshKey?: string | null
  notes?: string | null
  allowSelfHost?: boolean
}
export const listNetwork = () => api<NetworkEntry[]>('/api/admin/network')
/** Allows one or more `host:port` endpoints (or bare hosts with `defaultPort`), returning the updated list. */
export const addNetworkEntries = (
  endpoints: string[],
  defaultPort?: number,
  options?: { alias?: string; sshUser?: string; sshKey?: string; notes?: string; allowSelfHost?: boolean },
) =>
  api<NetworkEntry[]>('/api/admin/network', {
    method: 'POST',
    body: {
      endpoints,
      ...(defaultPort !== undefined ? { defaultPort } : {}),
      ...(options?.alias ? { alias: options.alias } : {}),
      ...(options?.sshUser ? { sshUser: options.sshUser } : {}),
      ...(options?.sshKey ? { sshKey: options.sshKey } : {}),
      ...(options?.notes ? { notes: options.notes } : {}),
      ...(options?.allowSelfHost ? { allowSelfHost: true } : {}),
    },
  })
export const updateNetworkEntry = (
  id: string,
  input: { alias?: string | null; sshUser?: string | null; sshKey?: string | null; notes?: string | null; reResolve?: boolean },
) => api<NetworkEntry>(`/api/admin/network/${encodeURIComponent(id)}`, { method: 'PUT', body: input })
/** Removes one address (204). 404 when it is already gone. */
export const removeNetworkEntry = (id: string) => api(`/api/admin/network/${encodeURIComponent(id)}`, { method: 'DELETE' })

/**
 * The org's web search setting. `kind` is `off` when none is set. `url` is a SearXNG server's address. The key itself is never sent:
 * `keySet` says one is stored, and `keyLast4` is its last four characters (only for a key of 12 or more).
 */
export type SearchKind = 'off' | 'brave' | 'searxng'
export type SearchView = { kind: SearchKind; url: string | null; keySet: boolean; keyLast4: string | null }
export const getSearch = () => api<SearchView>('/api/admin/search')
/** Saves the setting (204). An empty `apiKey` (null) keeps the stored key; `off` removes the setting. A 400 carries one plain sentence. */
export const saveSearch = (input: { kind: SearchKind; url: string | null; apiKey: string | null }) => api('/api/admin/search', { method: 'PUT', body: input })

export type GifAdminView = { enabled: boolean; hasKey: boolean; keyLast4: string | null }
export const getGifs = () => api<GifAdminView>('/api/admin/gifs')
export const saveGifs = (input: { enabled: boolean; apiKey: string | null }) =>
  api<GifAdminView>('/api/admin/gifs', { method: 'PUT', body: input })

export type ImageGenKind = 'off' | 'chatgpt-account' | 'provider' | 'openai' | 'gemini' | 'openai-custom'
export type ImageGenSize = 'auto' | '1024x1024' | '1536x1024' | '1024x1536'
export type ImageGenQuality = 'auto' | 'low' | 'medium' | 'high'
export type ImageGenView = {
  kind: ImageGenKind
  provider: string | null
  url: string | null
  model: string | null
  defaultSize: ImageGenSize
  defaultQuality: ImageGenQuality
  keySet: boolean
  keyLast4: string | null
  updatedAt: string | null
  chatGptAvailable: boolean
  usingChatGptDefault: boolean
}
export type PutImageGenInput = {
  kind: ImageGenKind
  provider: string | null
  url: string | null
  apiKey: string | null
  model: string | null
  defaultSize: ImageGenSize
  defaultQuality: ImageGenQuality
}
export type TestImageGenInput = {
  kind: Exclude<ImageGenKind, 'off'>
  provider: string | null
  url: string | null
  apiKey: string | null
  model: string | null
  defaultSize: ImageGenSize
  defaultQuality: ImageGenQuality
}
export type ImageGenTestView = {
  ok: boolean
  statusCode: number | null
  latencyMs: number
  imageBytes: number | null
  mediaType: string | null
  error: string | null
}
export const getImageGen = () => api<ImageGenView>('/api/admin/image-gen')
export const saveImageGen = (input: PutImageGenInput) => api('/api/admin/image-gen', { method: 'PUT', body: input })
export const testImageGen = (input: TestImageGenInput) =>
  api<ImageGenTestView>('/api/admin/image-gen/test', { method: 'POST', body: input })

export type DecisionClassifierKind = 'off' | 'gemini-provider' | 'gemini' | 'jev'
export type DecisionClassifierView = {
  kind: DecisionClassifierKind
  provider: string | null
  url: string | null
  model: string | null
  timeoutMs: number
  confidenceThreshold: number
  triageOptionalTurns: boolean
  routeModelComplexity: boolean
  autoAdjustReasoningEffort: boolean
  gateBackgroundLearners: boolean
  keySet: boolean
  keyLast4: string | null
  updatedAt: string | null
}
export type PutDecisionClassifierInput = {
  kind: DecisionClassifierKind
  provider: string | null
  url: string | null
  apiKey: string | null
  model: string | null
  timeoutMs: number
  confidenceThreshold: number
  triageOptionalTurns: boolean
  routeModelComplexity: boolean
  autoAdjustReasoningEffort: boolean
  gateBackgroundLearners: boolean
}
export type TestDecisionClassifierInput = {
  kind: Exclude<DecisionClassifierKind, 'off'>
  provider: string | null
  url: string | null
  apiKey: string | null
  model: string | null
  timeoutMs: number
}
export type DecisionClassifierTestView = {
  ok: boolean
  statusCode: number | null
  latencyMs: number
  model: string | null
  sampleProbability: number | null
  sampleConfidence: number | null
  error: string | null
}
export type DecisionLogRow = {
  id: string
  at: string
  purpose: string
  provider: string
  model: string
  succeeded: boolean
  fault: string | null
  verdict: string | null
  confidence: number | null
  latencyMs: number
}
export const getDecisionClassifier = () => api<DecisionClassifierView>('/api/admin/decision-classifier')
export const saveDecisionClassifier = (input: PutDecisionClassifierInput) =>
  api('/api/admin/decision-classifier', { method: 'PUT', body: input })
export const testDecisionClassifier = (input: TestDecisionClassifierInput) =>
  api<DecisionClassifierTestView>('/api/admin/decision-classifier/test', { method: 'POST', body: input })
export const listRecentDecisions = () => api<DecisionLogRow[]>('/api/admin/decision-classifier/recent')

export type ExternalMemoryProviderKind = 'None' | 'Hindsight' | 'Mcp'
export type ExternalMemoryMode = 'Augment' | 'ReplaceRecall'
export type ExternalMemoryBankMapping = {
  id: string
  targetKind: 'private' | 'room' | 'org' | 'group'
  targetId: string
  agentId: string | null
  bankId: string
  readOnly: boolean
  excludePrivateWrites?: boolean
}
export type ExternalMemoryProviderView = {
  providerKind: ExternalMemoryProviderKind
  baseUrl: string | null
  bankPrefix: string | null
  apiKeySet: boolean
  apiKeyLast4: string | null
  mode: ExternalMemoryMode
  timeoutSeconds: number
  updatedAt: string | null
  isolatePrivateByAgent?: boolean
  bankMappings?: ExternalMemoryBankMapping[]
  orgId?: string | null
  mcpServerSlug?: string | null
  mcpRecallTool?: string | null
  mcpRecallQueryArg?: string | null
  mcpRetainTool?: string | null
  mcpRetainTextArg?: string | null
  mcpScopeArg?: string | null
  mcpForgetTool?: string | null
  mcpForgetIdArg?: string | null
  supportsForget?: boolean
}
export type ComputedExternalBankView = {
  targetKind: 'private' | 'room' | 'agent'
  targetId: string
  targetName: string
  agentId: string | null
  agentName: string | null
  bankId: string
}
export type ExternalMemoryBanksView = {
  isolatePrivateByAgent: boolean
  computedBanks: ComputedExternalBankView[]
  mappings: ExternalMemoryBankMapping[]
}
export type ExternalMemoryTestView = {
  configured: boolean
  reachable: boolean
  statusCode: number | null
  latencyMs: number
}
export const getExternalMemoryProvider = () => api<ExternalMemoryProviderView>('/api/admin/memory-provider')
export const getExternalMemoryBanks = () => api<ExternalMemoryBanksView>('/api/admin/memory-provider/banks')
export const saveExternalMemoryProvider = (input: {
  providerKind: ExternalMemoryProviderKind
  baseUrl: string | null
  bankPrefix: string | null
  apiKey: string | null
  mode: ExternalMemoryMode
  timeoutSeconds: number
  isolatePrivateByAgent?: boolean
  bankMappings?: ExternalMemoryBankMapping[]
  orgId?: string | null
  mcpServerSlug?: string | null
  mcpRecallTool?: string | null
  mcpRecallQueryArg?: string | null
  mcpRetainTool?: string | null
  mcpRetainTextArg?: string | null
  mcpScopeArg?: string | null
  mcpForgetTool?: string | null
  mcpForgetIdArg?: string | null
}) => api('/api/admin/memory-provider', { method: 'PUT', body: input })
export const deleteExternalMemoryProvider = () => api('/api/admin/memory-provider', { method: 'DELETE' })
export const testExternalMemoryProvider = (input?: {
  providerKind?: ExternalMemoryProviderKind
  baseUrl?: string | null
  bankPrefix?: string | null
  apiKey?: string | null
  timeoutSeconds?: number
  mcpServerSlug?: string | null
  mcpRecallTool?: string | null
  mcpRetainTool?: string | null
  mcpForgetTool?: string | null
}) => api<ExternalMemoryTestView>('/api/admin/memory-provider/test', { method: 'POST', body: input ?? {} })

export type EmbeddingsView = {
  enabled: boolean
  provider: string | null
  model: string | null
  source: 'stored' | 'config' | 'off'
  updatedAt: string | null
}
export type PutEmbeddingsInput = {
  enabled: boolean
  provider: string | null
  model: string | null
}
export type EmbeddingsTestView = {
  ok: boolean
  dimensions: number | null
  key: string | null
  latencyMs: number
  error: string | null
}
export type ReembedAllResponse = {
  collectionsQueued: number
  documentsQueued: number
}
export const getEmbeddings = () => api<EmbeddingsView>('/api/admin/embeddings')
export const saveEmbeddings = (input: PutEmbeddingsInput) => api('/api/admin/embeddings', { method: 'PUT', body: input })
export const testEmbeddings = (input?: { provider?: string | null; model?: string | null }) =>
  api<EmbeddingsTestView>('/api/admin/embeddings/test', { method: 'POST', body: input ?? {} })
export const reembedAllKnowledge = () => api<ReembedAllResponse>('/api/admin/embeddings/reembed', { method: 'POST' })

export type MemoryReconciliationRunView = {
  lastRunAt: string
  status: string
  trigger: string
  notesDeduplicated: number
  learnedDeduplicated: number
  learnedSuperseded: number
  externalBanksConsolidated: number
  agentsProcessed: number
  error: string | null
}

export type MemoryReconciliationStatusView = {
  scheduleName: string
  cron: string
  lastRun: MemoryReconciliationRunView | null
}

export const getMemoryReconciliation = () =>
  api<MemoryReconciliationStatusView>('/api/admin/memory/reconciliation')
export const runMemoryReconciliation = () =>
  api<{ queued: boolean; scheduledAt: string }>('/api/admin/memory/reconciliation/run', { method: 'POST' })

export const listSharedRooms = () => api<Room[]>('/api/admin/rooms')
/** A chat as the admin list shows it. The server sends no title: an admin picks a chat to delete without reading it. */
export type AdminThreadRow = { id: string; startedAt: string }
export const listAdminRoomThreads = (roomId: string) => api<AdminThreadRow[]>(`/api/admin/rooms/${roomId}/threads`)

export const inviteLink = (code: string) => `${window.location.origin}/register?code=${encodeURIComponent(code)}`

export type TelegramBotSlotView = {
  agentId: string
  enabled: boolean
  tokenSet: boolean
  tokenLast4: string | null
  botHandle: string | null
  threadedMode: boolean
  running: boolean
}

export type TelegramAdminView = {
  enabled: boolean
  tokenSet: boolean
  tokenLast4: string | null
  botHandle: string | null
  threadedMode: boolean
  running: boolean
  linkedCount: number
  agentBots: TelegramBotSlotView[]
}

export const getAdminTelegramChannel = () => api<TelegramAdminView>('/api/admin/channels/telegram')
export const saveAdminTelegramChannel = (input: { enabled: boolean; botToken: string | null }) =>
  api('/api/admin/channels/telegram', { method: 'PUT', body: input })
export const deleteAdminTelegramChannel = () => api('/api/admin/channels/telegram', { method: 'DELETE' })
export const saveAdminAgentTelegramChannel = (agentId: string, input: { enabled: boolean; botToken: string | null }) =>
  api(`/api/admin/channels/telegram/agents/${encodeURIComponent(agentId)}`, { method: 'PUT', body: input })
export const deleteAdminAgentTelegramChannel = (agentId: string) =>
  api(`/api/admin/channels/telegram/agents/${encodeURIComponent(agentId)}`, { method: 'DELETE' })

export type DiscordBotSlotView = {
  agentId: string
  enabled: boolean
  tokenSet: boolean
  tokenLast4: string | null
  botHandle: string | null
  botUserId: string | null
  inviteUrl: string | null
  running: boolean
}

export type DiscordAdminView = {
  enabled: boolean
  tokenSet: boolean
  tokenLast4: string | null
  botHandle: string | null
  botUserId: string | null
  inviteUrl: string | null
  running: boolean
  linkedCount: number
  agentBots: DiscordBotSlotView[]
}

export const getAdminDiscordChannel = () => api<DiscordAdminView>('/api/admin/channels/discord')
export const saveAdminDiscordChannel = (input: { enabled: boolean; botToken: string | null }) =>
  api('/api/admin/channels/discord', { method: 'PUT', body: input })
export const deleteAdminDiscordChannel = () => api('/api/admin/channels/discord', { method: 'DELETE' })
export const saveAdminAgentDiscordChannel = (agentId: string, input: { enabled: boolean; botToken: string | null }) =>
  api(`/api/admin/channels/discord/agents/${encodeURIComponent(agentId)}`, { method: 'PUT', body: input })
export const deleteAdminAgentDiscordChannel = (agentId: string) =>
  api(`/api/admin/channels/discord/agents/${encodeURIComponent(agentId)}`, { method: 'DELETE' })

export type SlackBotSlotView = {
  agentId: string
  enabled: boolean
  botTokenSet: boolean
  botTokenLast4: string | null
  appTokenSet: boolean
  appTokenLast4: string | null
  botHandle: string | null
  botUserId: string | null
  running: boolean
}

export type SlackAdminView = {
  enabled: boolean
  botTokenSet: boolean
  botTokenLast4: string | null
  appTokenSet: boolean
  appTokenLast4: string | null
  botHandle: string | null
  botUserId: string | null
  running: boolean
  linkedCount: number
  agentBots: SlackBotSlotView[]
}

export const getAdminSlackChannel = () => api<SlackAdminView>('/api/admin/channels/slack')
export const saveAdminSlackChannel = (input: { enabled: boolean; botToken: string | null; appToken: string | null }) =>
  api('/api/admin/channels/slack', { method: 'PUT', body: input })
export const deleteAdminSlackChannel = () => api('/api/admin/channels/slack', { method: 'DELETE' })
export const saveAdminAgentSlackChannel = (
  agentId: string,
  input: { enabled: boolean; botToken: string | null; appToken: string | null },
) => api(`/api/admin/channels/slack/agents/${encodeURIComponent(agentId)}`, { method: 'PUT', body: input })
export const deleteAdminAgentSlackChannel = (agentId: string) =>
  api(`/api/admin/channels/slack/agents/${encodeURIComponent(agentId)}`, { method: 'DELETE' })

export type ChannelBridgePreset = 'matrix' | 'signal' | 'whatsapp' | 'teams' | 'custom'

export type ChannelBridgeAdminView = {
  slug: string
  channelId: string
  displayName: string
  preset: ChannelBridgePreset
  outboundUrl: string
  enabled: boolean
  allowPrivateNetwork: boolean
  supportsEdits: boolean
  supportsButtons: boolean
  supportsThreads: boolean
  supportsTyping: boolean
  supportsFiles: boolean
  signingSecretSet: boolean
  signingSecretLast4: string | null
  inboundWebhookPath: string
  inboundWebhookUrl: string | null
  linkedCount: number
  updatedAt: string | null
}

export type CreateChannelBridgeInput = {
  slug: string
  displayName: string
  preset: ChannelBridgePreset
  outboundUrl: string
  enabled: boolean
  allowPrivateNetwork: boolean
  signingSecret?: string | null
  supportsEdits: boolean
  supportsButtons: boolean
  supportsThreads: boolean
  supportsTyping: boolean
  supportsFiles: boolean
}

export type UpdateChannelBridgeInput = {
  displayName: string
  preset: ChannelBridgePreset
  outboundUrl: string
  enabled: boolean
  allowPrivateNetwork: boolean
  signingSecret?: string | null
  supportsEdits: boolean
  supportsButtons: boolean
  supportsThreads: boolean
  supportsTyping: boolean
  supportsFiles: boolean
}

export type ChannelBridgeSecretResult = {
  bridge: ChannelBridgeAdminView
  signingSecret: string
}

export type ChannelBridgeTestResult = {
  ok: boolean
  statusCode: number | null
  latencyMs: number
  error: string | null
}

export const listAdminChannelBridges = () =>
  api<ChannelBridgeAdminView[]>('/api/admin/channels/bridges')
export const createAdminChannelBridge = (input: CreateChannelBridgeInput) =>
  api<ChannelBridgeSecretResult>('/api/admin/channels/bridges', { method: 'POST', body: input })
export const updateAdminChannelBridge = (slug: string, input: UpdateChannelBridgeInput) =>
  api<ChannelBridgeAdminView>(`/api/admin/channels/bridges/${encodeURIComponent(slug)}`, { method: 'PUT', body: input })
export const deleteAdminChannelBridge = (slug: string) =>
  api(`/api/admin/channels/bridges/${encodeURIComponent(slug)}`, { method: 'DELETE' })
export const rotateAdminChannelBridgeSecret = (slug: string) =>
  api<ChannelBridgeSecretResult>(`/api/admin/channels/bridges/${encodeURIComponent(slug)}/rotate-secret`, { method: 'POST' })
export const testAdminChannelBridge = (slug: string) =>
  api<ChannelBridgeTestResult>(`/api/admin/channels/bridges/${encodeURIComponent(slug)}/test`, { method: 'POST' })

export type SystemEmailView = {
  enabled: boolean
  host: string
  port: number
  useImplicitTls: boolean
  requireStartTls: boolean
  username: string | null
  passwordSet: boolean
  fromAddress: string
  fromName: string | null
  updatedAt: string | null
}

export type SaveSystemEmailInput = {
  enabled: boolean
  host: string
  port: number
  useImplicitTls: boolean
  requireStartTls: boolean
  username: string | null
  password: string | null
  fromAddress: string
  fromName: string | null
}

export const getSystemEmail = () => api<SystemEmailView>('/api/admin/system-email')
export const saveSystemEmail = (input: SaveSystemEmailInput) =>
  api<SystemEmailView>('/api/admin/system-email', { method: 'PUT', body: input })
export const testSystemEmail = (toEmail?: string | null) =>
  api<{ ok: boolean; error?: string | null }>('/api/admin/system-email/test', {
    method: 'POST',
    body: { toEmail: toEmail ?? null },
  })

export type SkillReviewModel = { provider: string; model: string }
export type OrgSettingsView = {
  id: string
  name: string
  allowPersonalDevices?: boolean
  allowDirectNodeWorkspaces?: boolean
  allowExternalNodeAgents?: boolean
  allowSshWorkspaces?: boolean
  allowPersonalSshWorkspaces?: boolean
  skillReviewModel?: SkillReviewModel | null
  toolOutputRetentionDays?: number
  auditRetentionDays?: number
}
export const getAdminOrg = () => api<OrgSettingsView>('/api/admin/org')
export const renameAdminOrg = (name: string) =>
  api<OrgSettingsView>('/api/admin/org', { method: 'PUT', body: { name } })
export const updateAdminOrgRetention = (days: number) =>
  api<{ toolOutputRetentionDays: number }>('/api/admin/org/tool-output-retention', { method: 'PUT', body: { days } })
export const updateAdminOrgAuditRetention = (days: number) =>
  api<{ auditRetentionDays: number }>('/api/admin/org/audit-retention', { method: 'PUT', body: { days } })
export const setAdminPersonalDevices = (allowPersonalDevices: boolean) =>
  api<{ allowPersonalDevices: boolean }>('/api/admin/personal-devices', {
    method: 'PUT',
    body: { allowPersonalDevices },
  })
export const setAdminDirectNodeWorkspaces = (allowDirectNodeWorkspaces: boolean) =>
  api<{ allowDirectNodeWorkspaces: boolean }>('/api/admin/direct-node-workspaces', {
    method: 'PUT',
    body: { allowDirectNodeWorkspaces },
  })
export const setAdminExternalNodeAgents = (allowExternalNodeAgents: boolean) =>
  api<{ allowExternalNodeAgents: boolean }>('/api/admin/external-node-agents', {
    method: 'PUT',
    body: { allowExternalNodeAgents },
  })
export const setAdminSkillReviewModel = (choice: SkillReviewModel | null) =>
  api<{ skillReviewModel: SkillReviewModel | null }>('/api/admin/skill-review-model', {
    method: 'PUT',
    body: choice ? { provider: choice.provider, model: choice.model } : { provider: null, model: null },
  })

export type OnboardingChecklistView = {
  dismissed: boolean
  hasProvider: boolean
  hasAgent: boolean
  hasNonDefaultOrgName: boolean
  hasInvitedSomeone: boolean
  hasSystemEmail: boolean
  hasChannel?: boolean
  hasSearch?: boolean
  hasMcpServer?: boolean
  hasPairedDevice?: boolean
  hasBoard?: boolean
  hasReviewedWorkspaceNetwork?: boolean
}

export const getAdminOnboarding = () => api<OnboardingChecklistView>('/api/admin/onboarding')
export const dismissAdminOnboarding = () => api('/api/admin/onboarding/dismiss', { method: 'POST' })

export type OnboardingQuickstartInput = {
  presetId?: string | null
  providerName?: string | null
  kind?: string | null
  baseUrl?: string | null
  apiKey?: string | null
  model?: string | null
  agentId?: string | null
  agentDisplayName?: string | null
  workspaceNetworkMode?: WorkspaceNetworkMode | null
  workspaceNetworkPresets?: string[] | null
}

export type OnboardingQuickstartOutcome = {
  provider: string
  model: string
  agentId: string
  createdAgent: boolean
  modelCount: number
  workspaceNetworkMode?: WorkspaceNetworkMode | null
}

export const runOnboardingQuickstart = (input: OnboardingQuickstartInput) =>
  api<OnboardingQuickstartOutcome>('/api/admin/onboarding/quickstart', {
    method: 'POST',
    body: input,
  })

export type TestProviderInput = {
  name?: string | null
  kind: string
  baseUrl?: string | null
  apiKey?: string | null
}
export type TestProviderResult = { ok: boolean; modelCount: number; error?: string | null }
export const testAdminProvider = (input: TestProviderInput) =>
  api<TestProviderResult>('/api/admin/providers/test', { method: 'POST', body: input })

export type ModelCostRow = {
  provider: string
  model: string
  calls: number
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  estimatedUsd: number
  rateSource: 'override' | 'catalog' | 'free' | 'unpriced'
  inputPerMillionUsd: number | null
  cachedInputPerMillionUsd: number | null
  outputPerMillionUsd: number | null
}

export type PersonCostRow = {
  personId: string | null
  ownerName: string
  calls: number
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  estimatedUsd: number
}

export type DayCostRow = {
  day: string
  calls: number
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  estimatedUsd: number
}

export type SpendCapAlertRow = {
  scope: 'org_daily' | 'org_monthly' | 'person_monthly'
  tier: 'threshold' | 'exceeded'
  personId: string | null
  ownerName: string | null
  currentUsd: number
  capUsd: number
  percentUsed: number
}

export type AdminCostSummary = {
  days: number
  todayUsd: number
  monthToDateUsd: number
  windowUsd: number
  byModel: ModelCostRow[]
  byPerson: PersonCostRow[]
  byDay: DayCostRow[]
  activeAlerts: SpendCapAlertRow[]
}

export type ModelPriceOverride = {
  provider: string
  model: string
  inputPerMillionUsd: number
  cachedInputPerMillionUsd: number
  outputPerMillionUsd: number
}

export type CostGovernance = {
  dailyOrgCapUsd: number | null
  monthlyOrgCapUsd: number | null
  monthlyPerPersonCapUsd: number | null
  alertThresholdPercent: number
  overrides: ModelPriceOverride[]
  updatedAt: string | null
  updatedBy: string | null
  enforceHardCaps: boolean
}

export type PutCostGovernanceInput = {
  dailyOrgCapUsd: number | null
  monthlyOrgCapUsd: number | null
  monthlyPerPersonCapUsd: number | null
  alertThresholdPercent: number
  overrides: ModelPriceOverride[]
  enforceHardCaps: boolean
}

export const getAdminCostSummary = (days = 30) => api<AdminCostSummary>(`/api/admin/cost-summary?days=${days}`)
export const getCostGovernance = () => api<CostGovernance>('/api/admin/cost-governance')
export const saveCostGovernance = (input: PutCostGovernanceInput) =>
  api<CostGovernance>('/api/admin/cost-governance', { method: 'PUT', body: input })

export type AuditCategory = 'all' | 'org' | 'room' | 'agent' | 'network'

export type AuditLogRow = {
  id: string
  category: Exclude<AuditCategory, 'all'>
  kind: string
  actor: string
  subject: string | null
  roomId: string | null
  jobId: string | null
  agentId: string | null
  host: string | null
  port: number | null
  at: string
}

export const listAdminAuditLog = (category: AuditCategory = 'all', limit = 200) =>
  api<AuditLogRow[]>(`/api/admin/audit-log?category=${encodeURIComponent(category)}&limit=${limit}`)

export type DiscoveredLocalRuntime = {
  kind: 'ollama' | 'lmstudio' | 'openai-compatible'
  suggestedSlug: string
  baseUrl: string
  models: string[]
}
export type LocalProviderDiscoveryResponse = {
  runtimes: DiscoveredLocalRuntime[]
}
export const discoverLocalProviders = (customBaseUrl?: string | null) =>
  api<LocalProviderDiscoveryResponse>('/api/admin/providers/discover-local', {
    method: 'POST',
    body: { customBaseUrl: customBaseUrl?.trim() || null },
  })

export type TableStorageRow = {
  tableName: string
  totalBytes: number
  tableBytes: number
  indexBytes: number
  liveRows: number
  deadRows: number
  lastAutovacuum: string | null
}

export type DatabaseStorageView = {
  databaseTotalBytes: number
  measuredTablesBytes: number
  tableCount: number
  tables: TableStorageRow[]
}

export const getAdminStorage = () => api<DatabaseStorageView>('/api/admin/storage')
