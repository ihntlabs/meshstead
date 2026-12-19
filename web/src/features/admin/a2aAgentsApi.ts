import type { A2aAgentView, A2aAuthScheme, A2aSkillSummaryView } from '@/features/chat/types'
import { api } from '@/shared/api/client'

export type { A2aAgentView, A2aAuthScheme, A2aSkillSummaryView }

export type A2aDiscoveredCardView = {
  baseUrl: string
  rpcEndpointUrl: string
  agentCardUrl: string
  name: string
  description: string | null
  protocolVersion: string | null
  streamingSupported: boolean
  isInternalHost: boolean
  resolvedAddresses: string[]
  skills: A2aSkillSummaryView[]
}

export type DiscoverA2aAgentInput = {
  url: string
  allowInternalNetwork?: boolean
  allowSelfHost?: boolean
  authScheme?: A2aAuthScheme
  authHeaderName?: string | null
  authToken?: string | null
}

export type CreateA2aAgentInput = {
  id: string
  displayName?: string | null
  soul?: string | null
  role?: string | null
  url: string
  allowInternalNetwork?: boolean
  allowSelfHost?: boolean
  authScheme?: A2aAuthScheme
  authHeaderName?: string | null
  authToken?: string | null
  groupIds?: string[]
}

export type UpdateA2aAgentInput = {
  displayName: string
  soul?: string | null
  role?: string | null
  url: string
  allowInternalNetwork?: boolean
  allowSelfHost?: boolean
  authScheme?: A2aAuthScheme
  authHeaderName?: string | null
  authToken?: string | null
  clearAuthToken?: boolean
  groupIds?: string[]
}

export const discoverA2aAgent = (body: DiscoverA2aAgentInput) =>
  api<A2aDiscoveredCardView>('/api/admin/a2a-agents/discover', {
    method: 'POST',
    body,
  })

export const createA2aAgent = (body: CreateA2aAgentInput) =>
  api<{ id: string }>('/api/admin/a2a-agents', {
    method: 'POST',
    body,
  })

export const updateA2aAgent = (id: string, body: UpdateA2aAgentInput) =>
  api<void>(`/api/admin/a2a-agents/${encodeURIComponent(id)}`, {
    method: 'PUT',
    body,
  })
