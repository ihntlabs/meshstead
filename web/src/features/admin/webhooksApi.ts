import { api } from '@/shared/api/client'

export type WebhookProviderKind = 'Generic' | 'GitHub' | 'Linear'

export type AdminWebhookView = {
  id: string
  slug: string
  endpointUrl: string
  name: string
  description: string | null
  provider: WebhookProviderKind
  enabled: boolean
  allowMemberBinding: boolean
  allowedEvents: string[]
  maxTimestampSkewSeconds: number
  hasPreviousSecretOverlap: boolean
  previousSecretExpiresAt: string | null
  receivedCount: number
  duplicateCount: number
  skippedBusyCount: number
  lastReceivedAt: string | null
  lastEventType: string | null
  createdAt: string
  updatedAt: string
}

export type AvailableWebhookView = {
  id: string
  slug: string
  name: string
  description: string | null
  provider: WebhookProviderKind
  allowedEvents: string[]
}

export type CreateWebhookInput = {
  name: string
  description?: string | null
  provider: WebhookProviderKind
  allowedEvents?: string[]
  maxTimestampSkewSeconds?: number
  allowMemberBinding?: boolean
  signingSecret?: string | null
}

export type UpdateWebhookInput = {
  name: string
  description?: string | null
  enabled: boolean
  allowedEvents?: string[] | null
  maxTimestampSkewSeconds?: number
  allowMemberBinding?: boolean
}

export type RotateWebhookSecretInput = {
  signingSecret?: string | null
}

export type CreateWebhookResponse = {
  webhook: AdminWebhookView
  signingSecret: string
}

export type RotateWebhookSecretResponse = {
  webhook: AdminWebhookView
  signingSecret: string
  previousSecretExpiresAt: string
}

export const getAdminWebhooks = () => api<AdminWebhookView[]>('/api/admin/webhooks')
export const getAvailableWebhooks = () => api<AvailableWebhookView[]>('/api/webhooks')

export const createAdminWebhook = (input: CreateWebhookInput) =>
  api<CreateWebhookResponse>('/api/admin/webhooks', { method: 'POST', body: input })

export const updateAdminWebhook = (id: string, input: UpdateWebhookInput) =>
  api<AdminWebhookView>(`/api/admin/webhooks/${id}`, { method: 'PUT', body: input })

export const rotateAdminWebhookSecret = (id: string, input?: RotateWebhookSecretInput) =>
  api<RotateWebhookSecretResponse>(`/api/admin/webhooks/${id}/rotate-secret`, { method: 'POST', body: input ?? {} })

export const revokePreviousWebhookSecret = (id: string) =>
  api<AdminWebhookView>(`/api/admin/webhooks/${id}/revoke-previous-secret`, { method: 'POST', body: {} })

export const deleteAdminWebhook = (id: string) =>
  api<void>(`/api/admin/webhooks/${id}`, { method: 'DELETE' })
