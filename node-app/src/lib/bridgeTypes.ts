export type NodeFilesPosture = 'Off' | 'Ask' | 'AllowInRoots'
export type NodeShellPosture = 'Off' | 'Ask' | 'Allow'
export type NodeScreenPosture = 'Off' | 'Ask' | 'Allow'
export type NodeCuaPosture = 'Off' | 'Ask' | 'Lease'
export type NodeApprovalDecision = 'AllowOnce' | 'Deny'

export interface NodePosture {
  files: NodeFilesPosture
  shell: NodeShellPosture
  allowedRootCount: number
  screen: NodeScreenPosture
  cua: NodeCuaPosture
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
}

export interface UiBridgeEvent {
  type:
    | 'status'
    | 'policy'
    | 'approval_requested'
    | 'approval_resolved'
    | 'cua_doctor'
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
