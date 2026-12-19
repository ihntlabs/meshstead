import type { WorkspaceHostScopeInput, WorkspaceHostScopeView } from '@/features/admin/workspaceHostsApi'
import { api } from '@/shared/api/client'

export type SshHostProbeView = {
  host: string
  port: number
  keyType: string
  keyBase64: string
  fingerprint: string
  isInternalHost: boolean
  resolvedAddresses: string[]
}

export type AdminSshTargetView = {
  id: string
  name: string
  host: string
  port: number
  username: string
  rootPath: string
  publicKeyLine: string
  pinnedHostKeyType: string
  pinnedHostKeyFingerprint: string
  isInternalHost: boolean
  allowSelfHost: boolean
  scope: WorkspaceHostScopeView
  createdAt: string
  updatedAt: string
  lastVerifiedAt: string | null
}

export type PersonalSshTargetView = {
  id: string
  name: string
  host: string
  port: number
  username: string
  rootPath: string
  publicKeyLine: string
  pinnedHostKeyType: string
  pinnedHostKeyFingerprint: string
  isInternalHost: boolean
  createdAt: string
  updatedAt: string
  lastVerifiedAt: string | null
}

export type AdminSshTargetsResponse = {
  allowSshWorkspaces: boolean
  allowPersonalSshWorkspaces: boolean
  targets: AdminSshTargetView[]
}

export type PersonalSshTargetsResponse = {
  allowSshWorkspaces: boolean
  allowPersonalSshWorkspaces: boolean
  targets: PersonalSshTargetView[]
}

export type SshTargetTestView = {
  ok: boolean
  message: string
  verifiedAt: string | null
}

export type ProbeSshHostInput = {
  host: string
  port?: number
  allowSelfHost?: boolean
}

export type CreateAdminSshTargetInput = {
  name: string
  host: string
  port: number
  username: string
  rootPath: string
  generateKey: boolean
  privateKeyPem?: string | null
  pinnedHostKeyType: string
  pinnedHostKeyBase64: string
  allowSelfHost?: boolean
  scope?: WorkspaceHostScopeInput
}

export type CreatePersonalSshTargetInput = {
  name: string
  host: string
  port: number
  username: string
  rootPath: string
  generateKey: boolean
  privateKeyPem?: string | null
  pinnedHostKeyType: string
  pinnedHostKeyBase64: string
}

// Admin endpoints
export const listAdminSshTargets = () =>
  api<AdminSshTargetsResponse>('/api/admin/ssh-targets')

export const probeAdminSshHost = (body: ProbeSshHostInput) =>
  api<SshHostProbeView>('/api/admin/ssh-targets/probe', {
    method: 'POST',
    body,
  })

export const createAdminSshTarget = (body: CreateAdminSshTargetInput) =>
  api<AdminSshTargetView>('/api/admin/ssh-targets', {
    method: 'POST',
    body,
  })

export const updateAdminSshTargetScope = (id: string, scope: WorkspaceHostScopeInput) =>
  api<WorkspaceHostScopeView>(`/api/admin/ssh-targets/${encodeURIComponent(id)}/scope`, {
    method: 'PUT',
    body: scope,
  })

export const testAdminSshTarget = (id: string) =>
  api<SshTargetTestView>(`/api/admin/ssh-targets/${encodeURIComponent(id)}/test`, {
    method: 'POST',
  })

export const deleteAdminSshTarget = (id: string) =>
  api<void>(`/api/admin/ssh-targets/${encodeURIComponent(id)}`, {
    method: 'DELETE',
  })

export const setAdminSshWorkspaces = (allowSshWorkspaces: boolean) =>
  api<{ allowSshWorkspaces: boolean }>('/api/admin/ssh-workspaces', {
    method: 'PUT',
    body: { allowSshWorkspaces },
  })

export const setAdminPersonalSshWorkspaces = (allowPersonalSshWorkspaces: boolean) =>
  api<{ allowPersonalSshWorkspaces: boolean }>('/api/admin/personal-ssh-workspaces', {
    method: 'PUT',
    body: { allowPersonalSshWorkspaces },
  })

// Personal endpoints
export const listPersonalSshTargets = () =>
  api<PersonalSshTargetsResponse>('/api/me/ssh-targets')

export const probePersonalSshHost = (body: Omit<ProbeSshHostInput, 'allowSelfHost'>) =>
  api<SshHostProbeView>('/api/me/ssh-targets/probe', {
    method: 'POST',
    body,
  })

export const createPersonalSshTarget = (body: CreatePersonalSshTargetInput) =>
  api<PersonalSshTargetView>('/api/me/ssh-targets', {
    method: 'POST',
    body,
  })

export const testPersonalSshTarget = (id: string) =>
  api<SshTargetTestView>(`/api/me/ssh-targets/${encodeURIComponent(id)}/test`, {
    method: 'POST',
  })

export const deletePersonalSshTarget = (id: string) =>
  api<void>(`/api/me/ssh-targets/${encodeURIComponent(id)}`, {
    method: 'DELETE',
  })
