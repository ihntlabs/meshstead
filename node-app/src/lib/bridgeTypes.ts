export type NodeFilesPosture = 'Off' | 'Ask' | 'AllowInRoots'
export type NodeShellPosture = 'Off' | 'Ask' | 'Allow'
export type NodeScreenPosture = 'Off' | 'Ask' | 'Allow'
export type NodeCuaPosture = 'Off' | 'Ask' | 'Lease'
export type NodeLocalMcpPosture = 'Off' | 'Ask' | 'Lease' | 'Allow'
export type NodeLocalMcpTransport = 'Stdio' | 'Http'
export type NodeApprovalDecision = 'AllowOnce' | 'Deny'

export interface LocalMcpServerConfig {
  slug: string
  name: string
  preset?: string | null
  transport: NodeLocalMcpTransport
  command?: string | null
  args: string[]
  env: Record<string, string>
  url?: string | null
  authHeaderName?: string | null
  authToken?: string | null
  workingDirectory?: string | null
  posture: NodeLocalMcpPosture
  leaseMinutes: number
  visionOnly: boolean
  disabledTools: string[]
  allowedTools: string[]
}

export interface LocalMcpPreset {
  id: string
  name: string
  description: string
  transport: NodeLocalMcpTransport
  command?: string | null
  args: string[]
  defaultEnv: Record<string, string>
  defaultPosture: NodeLocalMcpPosture
  defaultLeaseMinutes: number
  visionOnly: boolean
  featured: boolean
}

export interface NodeAdvertisedMcpTool {
  remoteName: string
  description?: string | null
  inputSchemaJson?: string | null
  readOnlyHint?: boolean | null
  destructiveHint?: boolean | null
}

export interface NodeAdvertisedMcpServer {
  slug: string
  name: string
  posture: NodeLocalMcpPosture
  visionOnly: boolean
  healthy: boolean
  error?: string | null
  tools?: NodeAdvertisedMcpTool[] | null
}

export interface McpDoctorCheck {
  name: string
  ok: boolean
  detail: string
}

export interface McpDoctorResult {
  slug: string
  ok: boolean
  message: string
  checks: McpDoctorCheck[]
  tools: string[]
}

export interface NodePosture {
  files: NodeFilesPosture
  shell: NodeShellPosture
  allowedRootCount: number
  screen: NodeScreenPosture
  cua: NodeCuaPosture
  localMcpServerCount?: number
}

export interface NodePolicyConfig {
  files: NodeFilesPosture
  shell: NodeShellPosture
  screen: NodeScreenPosture
  cua: NodeCuaPosture
  cuaLeaseMinutes: number
  cuaAllowedApps: string[]
  cuaDeniedApps: string[]
  cuaDriverPath?: string | null
  allowInRoots: string[]
  extraDenyPaths: string[]
  extraAskPaths: string[]
  allowedEnv: string[]
  nativePrompts: boolean
  approvalTimeoutSeconds: number
  localMcpServers?: LocalMcpServerConfig[]
}

export interface NodeApprovalPrompt {
  approvalId: string
  callKey: string
  tool: string
  summary: string
  path?: string | null
  detail?: string | null
  agentName?: string | null
  createdAt: string
  expiresAt: string
}

export interface NodeDaemonStatus {
  connected: boolean
  serverUrl?: string | null
  deviceId?: string | null
  deviceName?: string | null
  state: string
  posture: NodePosture
  pendingApprovals: number
  connectedSince?: string | null
  lastError?: string | null
  cuaLeaseExpiresAt?: string | null
  mcpLeaseExpiries?: Record<string, string> | null
}

export interface UiBridgeCommand {
  type:
    | 'get_state'
    | 'pair'
    | 'unpair'
    | 'update_policy'
    | 'decide'
    | 'revoke_cua'
    | 'cua_doctor'
    | 'mcp_presets'
    | 'add_mcp_server'
    | 'remove_mcp_server'
    | 'mcp_doctor'
    | 'revoke_mcp_lease'
    | 'refresh_mcp_tools'
    | 'reconnect'
    | 'shutdown'
  requestId?: string
  serverUrl?: string
  code?: string
  deviceName?: string
  policy?: NodePolicyConfig
  approvalId?: string
  decision?: NodeApprovalDecision
  leaseMinutes?: number
  slug?: string
  presetId?: string
  mcpServer?: LocalMcpServerConfig
}

export interface UiBridgeEvent {
  type:
    | 'status'
    | 'policy'
    | 'approval_requested'
    | 'approval_resolved'
    | 'cua_doctor'
    | 'mcp_presets'
    | 'mcp_doctor'
    | 'command_result'
    | 'log'
  requestId?: string | null
  ok?: boolean | null
  message?: string | null
  status?: NodeDaemonStatus | null
  version?: string | null
  tokenStorage?: string | null
  cuaDriverInstalled?: boolean | null
  cuaDriverPath?: string | null
  policy?: NodePolicyConfig | null
  approval?: NodeApprovalPrompt | null
  approvalId?: string | null
  decision?: NodeApprovalDecision | null
  doctorTools?: string[] | null
  mcpPresets?: LocalMcpPreset[] | null
  mcpServers?: NodeAdvertisedMcpServer[] | null
  doctorChecks?: McpDoctorCheck[] | null
  slug?: string | null
}

export interface BridgeSnapshot {
  latestStatus: UiBridgeEvent | null
  latestPolicy: UiBridgeEvent | null
  pendingApprovals: NodeApprovalPrompt[]
  recentLogs: string[]
  sidecarRunning: boolean
  sidecarError: string | null
  pendingDeepLink: string | null
}

export interface CuaDoctorResult {
  ok: boolean
  installed: boolean
  driverPath: string | null
  message: string
  tools: string[]
}
