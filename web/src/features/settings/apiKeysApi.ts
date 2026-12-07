import { api } from '@/shared/api/client'

export type ApiKeySummary = {
  id: string
  name: string
  keyPrefix: string
  defaultAgentId: string | null
  scopes: string[]
  createdAt: string
  lastUsedAt: string | null
}

export type ApiKeyCreated = {
  id: string
  name: string
  keyPrefix: string
  key: string
  defaultAgentId: string | null
  scopes: string[]
  createdAt: string
}

export type CreateApiKeyInput = {
  name: string
  defaultAgentId?: string | null
  allowAdmin?: boolean
}

export const listApiKeys = () => api<ApiKeySummary[]>('/api/me/api-keys')

export const createApiKey = ({ name, defaultAgentId, allowAdmin }: CreateApiKeyInput) =>
  api<ApiKeyCreated>('/api/me/api-keys', {
    method: 'POST',
    body: {
      name: name.trim(),
      defaultAgentId: defaultAgentId?.trim() || null,
      allowAdmin: Boolean(allowAdmin),
    },
  })

export const revokeApiKey = (id: string) =>
  api(`/api/me/api-keys/${encodeURIComponent(id)}`, { method: 'DELETE' })
