import { api } from '@/shared/api/client'

export type WorkspaceHostRoomScopeMode = 'AllOrgRooms' | 'SelectedRooms'

export type WorkspaceHostScopeView = {
  roomScope: WorkspaceHostRoomScopeMode
  allowedRoomIds: string[]
  allowedBoardIds: string[]
  allowScheduledJobs: boolean
  allowSubagents: boolean
}

export type WorkspaceHostScopeInput = WorkspaceHostScopeView

export type AdminWorkspaceHostRootView = {
  alias: string
  path: string
  gitRepo: boolean
}

export type AdminWorkspaceHostAcpAgentView = {
  slug: string
  preset: string
  displayName: string
  healthy: boolean
  error: string | null
}

export type AdminWorkspaceHostView = {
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
  workspacePosture: string
  allowGitWorktrees: boolean
  scope: WorkspaceHostScopeView
  workspaceRoots: AdminWorkspaceHostRootView[]
  acpAgents: AdminWorkspaceHostAcpAgentView[]
}

export type AdminWorkspaceHostsResponse = {
  allowWorkspaceHosts: boolean
  hosts: AdminWorkspaceHostView[]
}

export type WorkspaceHostPairCodeCreatedView = {
  code: string
  expiresAt: string
  serverUrl: string
  cliCommand: string
}

export const listWorkspaceHosts = () =>
  api<AdminWorkspaceHostsResponse>('/api/admin/workspace-hosts')

export const setWorkspaceHostsSetting = (allowWorkspaceHosts: boolean) =>
  api<{ allowWorkspaceHosts: boolean }>('/api/admin/workspace-hosts', {
    method: 'PUT',
    body: { allowWorkspaceHosts },
  })

export const createWorkspaceHostPairCode = (body: { name?: string | null; scope?: WorkspaceHostScopeInput }) =>
  api<WorkspaceHostPairCodeCreatedView>('/api/admin/workspace-hosts/pair-codes', {
    method: 'POST',
    body,
  })

export const updateWorkspaceHostScope = (deviceId: string, scope: WorkspaceHostScopeInput) =>
  api<WorkspaceHostScopeView>(`/api/admin/workspace-hosts/${encodeURIComponent(deviceId)}/scope`, {
    method: 'PUT',
    body: scope,
  })

export const renameWorkspaceHost = (deviceId: string, name: string) =>
  api<{ id: string; name: string; slug: string }>(`/api/admin/workspace-hosts/${encodeURIComponent(deviceId)}`, {
    method: 'PATCH',
    body: { name },
  })

export const setWorkspaceHostPaused = (deviceId: string, paused: boolean) =>
  api<{ id: string; paused: boolean }>(`/api/admin/workspace-hosts/${encodeURIComponent(deviceId)}/paused`, {
    method: 'PUT',
    body: { paused },
  })

export const revokeWorkspaceHost = (deviceId: string) =>
  api<void>(`/api/admin/workspace-hosts/${encodeURIComponent(deviceId)}`, {
    method: 'DELETE',
  })
