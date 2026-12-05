import { api } from '@/shared/api/client'

export type ApiKeySummary = {
  id: string
  name: string
  keyPrefix: string
  defaultAgentId: string | null
  createdAt: string
  lastUsedAt: string | null
}

export type ApiKeyCreated = {
  id: string
  name: string
  keyPrefix: string
  key: string
  defaultAgentId: string | null
  createdAt: string
}

export type CreateApiKeyInput = {
  name: string
  defaultAgentId?: string | null
}

export const listApiKeys = () => api<ApiKeySummary[]>('/api/me/api-keys')

export const createApiKey = ({ name, defaultAgentId }: CreateApiKeyInput) =>
  api<ApiKeyCreated>('/api/me/api-keys', {
    method: 'POST',
    body: {
      name: name.trim(),
      defaultAgentId: defaultAgentId?.trim() || null,
    },
  })

export const revokeApiKey = (id: string) =>
  api(`/api/me/api-keys/${encodeURIComponent(id)}`, { method: 'DELETE' })
