import { api } from '@/shared/api/client'

export type OrgGroup = {
  id: string
  name: string
  slug: string
  description: string
  members: string[]
  managers: string[]
  externalClaim: string | null
  createdAt: string
  updatedAt: string
}

export type CreateGroupInput = {
  name: string
  description?: string
  members?: string[]
  managers?: string[]
  externalClaim?: string | null
}

export type UpdateGroupInput = {
  name: string
  description?: string
  members?: string[]
  managers?: string[]
  externalClaim?: string | null
}

export const listGroups = () => api<OrgGroup[]>('/api/groups')

export const createGroup = (input: CreateGroupInput) =>
  api<OrgGroup>('/api/admin/groups', { method: 'POST', body: input })

export const updateGroup = (groupId: string, input: UpdateGroupInput) =>
  api<OrgGroup>(`/api/groups/${encodeURIComponent(groupId)}`, { method: 'PUT', body: input })

export const deleteGroup = (groupId: string) =>
  api(`/api/groups/${encodeURIComponent(groupId)}`, { method: 'DELETE' })
