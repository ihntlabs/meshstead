import { api } from '@/shared/api/client'

export type LanBridgeRoomScopeMode = 'AllOrgRooms' | 'SelectedRooms'

export type LanBridgeScopeView = {
  roomScope: LanBridgeRoomScopeMode
  allowedRoomIds: string[]
  allowScheduledJobs: boolean
  allowExternalChannels: boolean
  allowSubagents: boolean
}

export type AdminLanBridgeServiceView = {
  type: string
  slug: string
  name: string
  healthy: boolean
  readOnly: boolean
  error: string | null
}

export type AdminLanBridgeMcpServerView = {
  slug: string
  name: string
  posture: string
  visionOnly: boolean
  healthy: boolean
  error: string | null
  toolCount: number
}

export type AdminLanBridgeView = {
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
  paused: boolean
  connectedAt: string | null
  scope: LanBridgeScopeView
  services: AdminLanBridgeServiceView[]
  mcpServers: AdminLanBridgeMcpServerView[]
}

export type AdminLanBridgesResponse = {
  allowLanBridges: boolean
  bridges: AdminLanBridgeView[]
}

export type LanBridgePairCodeCreatedView = {
  code: string
  expiresAt: string
  serverUrl: string
  cliCommand: string
  dockerComposeYaml: string
  haAddonConfigSnippet: string
}

export type LanBridgeScopeInput = {
  roomScope: LanBridgeRoomScopeMode
  allowedRoomIds: string[]
  allowScheduledJobs: boolean
  allowExternalChannels: boolean
  allowSubagents: boolean
}

export const listLanBridges = () => api<AdminLanBridgesResponse>('/api/admin/bridges')

export const createLanBridgePairCode = (body: { name?: string | null; scope?: LanBridgeScopeInput }) =>
  api<LanBridgePairCodeCreatedView>('/api/admin/bridges/pair-codes', {
    method: 'POST',
    body: JSON.stringify(body),
  })

export const updateLanBridgeScope = (deviceId: string, scope: LanBridgeScopeInput) =>
  api<LanBridgeScopeView>(`/api/admin/bridges/${encodeURIComponent(deviceId)}/scope`, {
    method: 'PUT',
    body: JSON.stringify(scope),
  })

export const renameLanBridge = (deviceId: string, name: string) =>
  api<{ id: string; name: string; slug: string }>(`/api/admin/bridges/${encodeURIComponent(deviceId)}`, {
    method: 'PATCH',
    body: JSON.stringify({ name }),
  })

export const setLanBridgePaused = (deviceId: string, paused: boolean) =>
  api<{ id: string; paused: boolean }>(`/api/admin/bridges/${encodeURIComponent(deviceId)}/paused`, {
    method: 'PUT',
    body: JSON.stringify({ paused }),
  })

export const revokeLanBridge = (deviceId: string) =>
  api<void>(`/api/admin/bridges/${encodeURIComponent(deviceId)}`, {
    method: 'DELETE',
  })

export const setLanBridgesSetting = (allowLanBridges: boolean) =>
  api<{ allowLanBridges: boolean }>('/api/admin/lan-bridges', {
    method: 'PUT',
    body: JSON.stringify({ allowLanBridges }),
  })
