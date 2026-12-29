import { api } from '@/shared/api/client'

export type OAuthProviderKey = string

export type OAuthClientAdminView = {
  provider: string
  displayName: string
  setupHelp: string
  enabled: boolean
  configured: boolean
  source: 'org' | 'env' | 'none'
  clientId: string
  clientSecretSet: boolean
  clientSecretLast4: string | null
  callbackUrl: string
  updatedAt: string | null
}

export type OAuthAvailabilityView = Record<string, boolean>

export const getMyOAuthAvailability = () => api<OAuthAvailabilityView>('/api/me/oauth-clients')

export const getAdminOAuthClients = () => api<OAuthClientAdminView[]>('/api/admin/oauth-clients')

export const putAdminOAuthClient = (
  provider: string,
  input: { enabled: boolean; clientId: string; clientSecret?: string | null },
) => api<OAuthClientAdminView>(`/api/admin/oauth-clients/${encodeURIComponent(provider)}`, { method: 'PUT', body: input })

export const deleteAdminOAuthClient = (provider: string) =>
  api<OAuthClientAdminView>(`/api/admin/oauth-clients/${encodeURIComponent(provider)}`, { method: 'DELETE' })

export type StartGoogleMailCalOAuthInput = {
  label?: string | null
  mailAccessMode?: 'full' | 'draft_only' | 'read_only'
  includeMail?: boolean
  includeCalendar?: boolean
  allowInSharedRoomsWithApproval?: boolean
  defaultCalendarId?: string | null
  returnUrl?: string | null
}

export const startGoogleMailCalOAuth = (input: StartGoogleMailCalOAuthInput) =>
  api<{ authorizeUrl: string }>('/api/me/mail-calendar/oauth/google/start', { method: 'POST', body: input })

export type StartAdminGoogleMailCalOAuthInput = StartGoogleMailCalOAuthInput & {
  scope: 'org' | 'agent'
  agentId?: string | null
}

export const startAdminGoogleMailCalOAuth = (input: StartAdminGoogleMailCalOAuthInput) =>
  api<{ authorizeUrl: string }>('/api/admin/mail-calendar/oauth/google/start', { method: 'POST', body: input })

export const startConnectionOAuth = (
  kind: string,
  input: { scopePreset?: string | null; returnUrl?: string | null },
) =>
  api<{ authorizeUrl: string }>(`/api/oauth/connections/${encodeURIComponent(kind)}/start`, {
    method: 'POST',
    body: input,
  })

export type McpOAuthConnectionView = {
  slug: string
  name: string
  url: string
  ready: boolean
  connected: boolean
  connectedAt: string | null
  accessTokenExpiresAt: string | null
  hasRefreshToken: boolean
  grantedScopes: string | null
  needsReconnect: boolean
  reconnectRequired?: boolean
  lastRefreshError?: string | null
  supportsUpstreamRevocation?: boolean
}

export const listMyMcpOAuth = () => api<McpOAuthConnectionView[]>('/api/me/mcp/oauth')

export const startMcpOAuth = (slug: string, returnUrl = '/settings/integrations?tab=connections') =>
  api<{ authorizeUrl: string }>(`/api/oauth/mcp/${encodeURIComponent(slug)}/start`, {
    method: 'POST',
    body: { returnUrl },
  })

export const disconnectMcpOAuth = (slug: string) =>
  api<void>(`/api/me/mcp/oauth/${encodeURIComponent(slug)}`, { method: 'DELETE' })
