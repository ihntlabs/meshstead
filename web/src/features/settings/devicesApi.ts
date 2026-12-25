import { api } from '@/shared/api/client'

export type UserDeviceMcpServerView = {
  slug: string
  name: string
  posture: 'Off' | 'Ask' | 'Lease' | 'Allow' | string
  toolCount: number
  healthy: boolean
}

export type NodeWorkspacePosture = 'Scrubbed' | 'DevToolchain' | 'Unconfined'

export type AdvertisedWorkspaceRootView = {
  alias: string
  isGitRepo: boolean
  displayLeaf: string
}

export type AdvertisedAcpAgentView = {
  slug: string
  preset: string
  displayName: string
  agentId: string
  defaultRootAlias: string | null
}

export type UserDeviceView = {
  id: string
  name: string
  slug: string
  tokenPrefix: string
  os: string | null
  arch: string | null
  clientVersion: string | null
  createdAt: string
  lastSeenAt: string | null
  online: boolean
  inGraceWindow: boolean
  filesPosture: 'Off' | 'Ask' | 'AllowInRoots' | string
  shellPosture: 'Off' | 'Ask' | 'Allow' | string
  screenPosture?: 'Off' | 'Ask' | 'Allow' | string
  cuaPosture?: 'Off' | 'Ask' | 'Lease'
  workspacePosture?: NodeWorkspacePosture
  allowGitWorktrees?: boolean
  workspaceRoots?: AdvertisedWorkspaceRootView[] | null
  acpAgents?: AdvertisedAcpAgentView[]
  allowedRootCount: number
  connectedAt: string | null
  paused?: boolean
  mcpServers?: UserDeviceMcpServerView[] | null
}

export type MyDevicesResponse = {
  allowPersonalDevices: boolean
  devices: UserDeviceView[]
}

export type PairCodeCreatedView = {
  code: string
  expiresAt: string
  serverUrl: string
  command: string
}

export type RenamedDeviceView = {
  id: string
  name: string
  slug: string
}

export type DevicePausedView = {
  id: string
  paused: boolean
}

export type NodeApprovalBanner = {
  threadId: string
  turnId: string
  deviceId: string
  deviceName: string
  callKey: string
  tool: string
  summary: string
  state: 'awaiting_approval' | 'running' | 'completed' | 'cancelled' | string
  approvalId?: string | null
}

export const listMyDevices = () => api<MyDevicesResponse>('/api/me/devices')

export const listPendingNodeApprovals = (threadId?: string) =>
  api<NodeApprovalBanner[]>(
    threadId
      ? `/api/me/devices/pending-approvals?threadId=${encodeURIComponent(threadId)}`
      : '/api/me/devices/pending-approvals',
  )

export const createDevicePairCode = (name?: string | null) =>
  api<PairCodeCreatedView>('/api/me/devices/pair-codes', {
    method: 'POST',
    body: { name: name?.trim() || null },
  })

export const renameDevice = (deviceId: string, name: string) =>
  api<RenamedDeviceView>(`/api/me/devices/${encodeURIComponent(deviceId)}`, {
    method: 'PATCH',
    body: { name: name.trim() },
  })

export const setDevicePaused = (deviceId: string, paused: boolean) =>
  api<DevicePausedView>(`/api/me/devices/${encodeURIComponent(deviceId)}/paused`, {
    method: 'PUT',
    body: { paused },
  })

export const cancelNodeCall = (deviceId: string, callKey: string) =>
  api<void>(`/api/me/devices/${encodeURIComponent(deviceId)}/calls/cancel`, {
    method: 'POST',
    body: { callKey },
  })

export const revokeDevice = (deviceId: string) =>
  api<void>(`/api/me/devices/${encodeURIComponent(deviceId)}`, {
    method: 'DELETE',
  })
